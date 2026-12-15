using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.ServiceModel;
using System.ServiceProcess;
using System.Threading;
using IronCity.Common;
using IronCity.Core;

namespace OmenSuperHub.CpuVoltage {
  /// <summary>
  /// 直连 Intel XTU 的 WCF 调优接口。不需要 HP OGH 插件、Manifest、PFN 或签名，
  /// 只要求本机安装 Intel XTU 并且 XTU3SERVICE 可启动。
  /// </summary>
  internal sealed class XtuWcfBackend : IDisposable {
    private const string ServiceName = "XTU3SERVICE";
    private const string EndpointAddressText = "net.pipe://localhost/ExtremeTuningUtility/Tuning";
    private const uint CoreControlId = 0x22;   // CpuVoltageOffset，单位 mV
    private const uint CacheControlId = 0x4F;  // Ring Voltage Offset，单位 mV

    private ChannelFactory<IXtuTuning> _factory;
    private IXtuTuning _channel;
    private XtuTuningControl _coreControl;
    private XtuTuningControl _cacheControl;
    private bool _hasCache;
    private bool _connected;

    public bool Probe(out string error) {
      error = null;
      Dispose();

      if (!EnsureService(out error))
        return false;

      try {
        var binding = new NetNamedPipeBinding(NetNamedPipeSecurityMode.Transport) {
          ReceiveTimeout = TimeSpan.FromSeconds(20),
          SendTimeout = TimeSpan.FromSeconds(20),
          OpenTimeout = TimeSpan.FromSeconds(10),
          CloseTimeout = TimeSpan.FromSeconds(5),
          MaxReceivedMessageSize = 16 * 1024 * 1024,
          MaxBufferSize = 16 * 1024 * 1024
        };
        _factory = new ChannelFactory<IXtuTuning>(binding, new EndpointAddress(EndpointAddressText));
        _channel = _factory.CreateChannel();
        if (!_channel.Connect()) {
          error = "XTU3SERVICE 拒绝连接（可能已被其他调优程序占用）。";
          Dispose();
          return false;
        }
        _connected = true;

        List<XtuTuningControl> controls = _channel.GetAllControls();
        if (controls == null || controls.Count == 0) {
          error = "XTU3SERVICE 未返回任何调优控制项。";
          Dispose();
          return false;
        }

        if (!TryFindControl(controls, CoreControlId, "CpuVoltageOffset", out _coreControl, out error)) {
          Dispose();
          return false;
        }
        if (_coreControl.ReadOnly || !_coreControl.Enabled) {
          error = "XTU 的 CpuVoltageOffset 控制项不可写。";
          Dispose();
          return false;
        }

        _hasCache = TryFindControl(controls, CacheControlId, "Ring Voltage Offset", out _cacheControl, out _);
        if (_hasCache && (_cacheControl.ReadOnly || !_cacheControl.Enabled))
          _hasCache = false;

        error = null;
        return true;
      } catch (Exception ex) {
        error = "XTU WCF 连接失败：" + Flatten(ex);
        Dispose();
        return false;
      }
    }

    public CpuVoltageReading Read(out string error) {
      error = null;
      if (!_connected || _channel == null) {
        error = "XTU 后端未初始化";
        return null;
      }

      try {
        // 让 XTU3SERVICE 从硬件重新同步 ActiveValue，避免读到服务缓存中的旧值。
        try { _channel.RefreshActiveValuesFromHardwareAccess(); } catch { }
        XtuTuningControl core = _channel.GetControl(_coreControl.Id);
        XtuTuningControl cache = _hasCache ? _channel.GetControl(_cacheControl.Id) : default(XtuTuningControl);
        _coreControl = core;
        if (_hasCache) _cacheControl = cache;

        var reading = new CpuVoltageReading {
          Backend = CpuVoltageBackendKind.Xtu,
          Core = ToMillivolts(core.ActiveValue),
          Cache = _hasCache ? (int?)ToMillivolts(cache.ActiveValue) : null,
          CoreDefault = ToMillivolts(core.DefaultValue),
          CacheDefault = _hasCache ? (int?)ToMillivolts(cache.DefaultValue) : null,
          SupportsCache = _hasCache,
          CoreEnabled = !core.ReadOnly && core.Enabled,
          CacheEnabled = _hasCache && !cache.ReadOnly && cache.Enabled,
          ValuesKnown = true,
          Error = null
        };
        if (!reading.CoreEnabled)
          reading.Error = "XTU Core 电压控制项不可写";
        else if (_hasCache && !reading.CacheEnabled)
          reading.Error = "XTU Cache 电压控制项不可写";
        return reading;
      } catch (Exception ex) {
        error = "读取 XTU 电压失败：" + Flatten(ex);
        return null;
      }
    }

    public CpuVoltageApplyResult Apply(int? core, int? cache) {
      var result = new CpuVoltageApplyResult();
      if (!_connected || _channel == null) {
        result.Error = "XTU 后端未初始化";
        return result;
      }
      if (core.HasValue && (core.Value < -100 || core.Value > 0)) {
        result.Error = "Core 电压偏移必须在 -100 ~ 0 mV 之间。";
        return result;
      }
      if (cache.HasValue && !_hasCache) {
        result.Error = "当前 XTU 没有可用的 Cache 电压控制项。";
        return result;
      }
      if (cache.HasValue && (cache.Value < -100 || cache.Value > 0)) {
        result.Error = "Cache 电压偏移必须在 -100 ~ 0 mV 之间。";
        return result;
      }

      string error;
      CpuVoltageReading before = Read(out error);
      if (before == null) {
        result.Error = error ?? "XTU 读取当前电压失败";
        return result;
      }

      int coreTarget = core ?? before.Core;
      int cacheTarget = cache ?? before.Cache ?? 0;
      var proposals = new List<XtuTuningProposal> {
        new XtuTuningProposal { Id = _coreControl.Id, Value = coreTarget }
      };
      if (_hasCache)
        proposals.Add(new XtuTuningProposal { Id = _cacheControl.Id, Value = cacheTarget });

      var token = new SdkClientToken { ProcessId = Process.GetCurrentProcess().Id };
      try {
        List<XtuTuningProposalResult> delta;
        bool requiresReboot;
        TuningResult proposed = _channel.ProposeChange(proposals, token, out delta, out requiresReboot, false);
        if (!IsTuningSuccess(proposed, _coreControl.Id, _hasCache ? _cacheControl.Id : 0)) {
          result.Error = "XTU 拒绝电压提案：" + DescribeTuning(proposed);
          TryDiscard(token);
          return result;
        }

        TuningResult applied = _channel.ApplyChanges(false, 0, token);
        if (!IsTuningSuccess(applied, _coreControl.Id, _hasCache ? _cacheControl.Id : 0)) {
          result.Error = "XTU 应用电压失败：" + DescribeTuning(applied);
          TryDiscard(token);
          return result;
        }

        CpuVoltageReading after = ReadUntil(coreTarget, cacheTarget, out error);
        if (after == null) {
          result.Success = true;
          result.RequiresReboot = requiresReboot;
          result.Warning = "电压已提交，但读回失败：" + (error ?? "未知错误");
          return result;
        }

        result.Success = true;
        result.RequiresReboot = requiresReboot;
        result.Reading = after;
        if (after.Core != coreTarget || (_hasCache && after.Cache != cacheTarget)) {
          result.Warning = string.Format(
            "XTU 已提交，但读回值与目标不一致（目标 Core={0} mV、Cache={1}；读回 Core={2} mV、Cache={3}）。",
            coreTarget, _hasCache ? cacheTarget.ToString() : "--",
            after.Core, _hasCache && after.Cache.HasValue ? after.Cache.Value.ToString() : "--");
        }
        return result;
      } catch (Exception ex) {
        result.Error = "XTU 写入异常：" + Flatten(ex);
        TryDiscard(token);
        return result;
      }
    }

    private CpuVoltageReading ReadUntil(int coreTarget, int cacheTarget, out string error) {
      CpuVoltageReading last = null;
      error = null;
      for (int i = 0; i < 5; i++) {
        string readError;
        last = Read(out readError);
        if (last == null) {
          error = readError;
          return null;
        }
        if (last.Core == coreTarget && (!_hasCache || last.Cache == cacheTarget))
          return last;
        Thread.Sleep(100);
      }
      return last;
    }

    private void TryDiscard(SdkClientToken token) {
      try {
        List<XtuTuningProposalResult> ignored;
        _channel.DiscardChanges(token, out ignored);
      } catch { }
    }

    private static bool IsTuningSuccess(TuningResult result, params uint[] controlIds) {
      if (result.GeneralCode == TuningErrorCode.DidNotAttempt) {
        // 提案与当前值相同：服务不会真正执行，但所有返回值都为空即视为无操作成功。
        return result.AllCodes == null || result.AllCodes.Count == 0;
      }
      if (result.GeneralCode != TuningErrorCode.Success)
        return false;

      if (result.AllCodes == null)
        return true;
      foreach (var pair in result.AllCodes) {
        if (controlIds != null && controlIds.Contains(pair.Key) &&
            pair.Value != TuningErrorCode.Success && pair.Value != TuningErrorCode.DidNotAttempt)
          return false;
      }
      return true;
    }

    private static string DescribeTuning(TuningResult result) {
      string text = result.GeneralCode.ToString();
      if (result.AllCodes == null || result.AllCodes.Count == 0)
        return text;
      var errors = result.AllCodes
        .Where(pair => pair.Value != TuningErrorCode.Success && pair.Value != TuningErrorCode.DidNotAttempt)
        .Select(pair => "0x" + pair.Key.ToString("X") + "=" + pair.Value);
      string detail = string.Join(",", errors.ToArray());
      return string.IsNullOrEmpty(detail) ? text : text + "（" + detail + "）";
    }

    private static bool TryFindControl(List<XtuTuningControl> controls,
                                       uint preferredId,
                                       string preferredName,
                                       out XtuTuningControl control,
                                       out string error) {
      control = controls.FirstOrDefault(c => c.Id == preferredId);
      if (control.Id == 0) {
        control = controls.FirstOrDefault(c =>
          string.Equals(GetControlName(c), preferredName, StringComparison.OrdinalIgnoreCase));
      }
      if (control.Id == 0) {
        control = controls.FirstOrDefault(c => {
          string name = GetControlName(c);
          return !string.IsNullOrEmpty(name) &&
                 name.IndexOf(preferredName, StringComparison.OrdinalIgnoreCase) >= 0;
        });
      }
      if (control.Id == 0) {
        error = "XTU 未提供 " + preferredName + " 控制项。";
        return false;
      }
      error = null;
      return true;
    }

    private static string GetControlName(XtuTuningControl control) {
      try {
        return ControlIdHelper.ControlIdToControlName(control.Id);
      } catch {
        return null;
      }
    }

    private static int ToMillivolts(decimal value) {
      decimal rounded = decimal.Round(value, 0, MidpointRounding.AwayFromZero);
      if (rounded > int.MaxValue) return int.MaxValue;
      if (rounded < int.MinValue) return int.MinValue;
      return (int)rounded;
    }

    private static string Flatten(Exception ex) {
      Exception current = ex;
      while (current.InnerException != null)
        current = current.InnerException;
      return current.Message;
    }

    private static bool EnsureService(out string error) {
      error = null;
      try {
        using (var service = new ServiceController(ServiceName)) {
          if (service.Status == ServiceControllerStatus.Running)
            return true;
          if (service.Status == ServiceControllerStatus.StartPending) {
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            return service.Status == ServiceControllerStatus.Running;
          }
          service.Start();
          service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
          return service.Status == ServiceControllerStatus.Running;
        }
      } catch (InvalidOperationException) {
        error = "未检测到 Intel XTU（XTU3SERVICE 未安装）。";
        return false;
      } catch (Exception ex) {
        error = "XTU3SERVICE 启动失败：" + Flatten(ex);
        return false;
      }
    }

    public void Dispose() {
      _connected = false;
      if (_channel != null) {
        try { _channel.Disconnect(); } catch { }
        try { ((IClientChannel)_channel).Close(); } catch {
          try { ((IClientChannel)_channel).Abort(); } catch { }
        }
      }
      _channel = null;
      if (_factory != null) {
        try { _factory.Close(); } catch {
          try { _factory.Abort(); } catch { }
        }
      }
      _factory = null;
      _hasCache = false;
    }
  }
}
