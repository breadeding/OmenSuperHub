using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.ServiceModel;
using System.ServiceProcess;
using System.Threading;
using IronCity.Common;
using IronCity.Core;

namespace OmenSuperHub.IccMax {
  internal sealed class IccMaxXtuInfo {
    public uint ControlId;
    public decimal[] SupportedValues;
    public decimal MinFinite;
    public decimal MaxFinite;
    public decimal Step;
    public decimal UnlimitedValue;
    public bool SupportsUnlimited;
    public decimal ActiveRaw;
    public bool ActiveIsUnlimited;
    public decimal DefaultRaw;
    public bool DefaultIsUnlimited;
  }

  internal sealed class IccMaxXtuApplyResult {
    public bool Success;
    public bool RequiresReboot;
    public string Error;
    public string Warning;
    public decimal ActiveRaw;
    public bool ActiveIsUnlimited;
  }

  /// <summary>
  /// 通过 Intel XTU WCF 接口读写 Core Icc Max（Processor Core Icc Max，ID 0x66）。
  /// 只使用 XTU 控制项自身的取值范围与步进。
  /// </summary>
  internal sealed class XtuIccMaxBackend : IDisposable {
    private const string ServiceName = "XTU3SERVICE";
    private const string EndpointAddressText = "net.pipe://localhost/ExtremeTuningUtility/Tuning";
    private const uint CoreIccMaxControlId = 0x66;
    private const string CoreIccMaxControlName = "Processor Core Icc Max";
    private const decimal UnlimitedSentinel = 4294967294m;
    private const decimal UnlimitedThreshold = 100000m;

    private ChannelFactory<IXtuTuning> _factory;
    private IXtuTuning _channel;
    private XtuTuningControl _control;
    private IccMaxXtuInfo _info;
    private bool _connected;

    public IccMaxXtuInfo Info {
      get { return _info; }
    }

    public bool Connect(out string error) {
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

        if (!TryFindControl(controls, CoreIccMaxControlId, CoreIccMaxControlName, out _control, out error)) {
          Dispose();
          return false;
        }
        if (_control.ReadOnly || !_control.Enabled) {
          error = "XTU 的 Processor Core Icc Max 控制项不可写。";
          Dispose();
          return false;
        }

        List<decimal> rawValues = _control.SupportedValues;
        if (rawValues == null || rawValues.Count == 0) {
          error = "XTU 的 Processor Core Icc Max 未提供可选值。";
          Dispose();
          return false;
        }

        decimal[] sorted = rawValues.Distinct().OrderBy(v => v).ToArray();
        decimal[] finite = sorted.Where(v => v > 0 && v < UnlimitedThreshold).ToArray();
        if (finite.Length < 2) {
          error = "XTU 的 Processor Core Icc Max 可选值范围无效。";
          Dispose();
          return false;
        }

        decimal minStep = decimal.MaxValue;
        for (int i = 1; i < finite.Length; i++) {
          decimal diff = finite[i] - finite[i - 1];
          if (diff > 0 && diff < minStep)
            minStep = diff;
        }
        if (minStep == decimal.MaxValue || minStep <= 0) {
          error = "XTU 的 Processor Core Icc Max 步进无效。";
          Dispose();
          return false;
        }

        var info = new IccMaxXtuInfo {
          ControlId = _control.Id,
          SupportedValues = finite,
          MinFinite = finite[0],
          MaxFinite = finite[finite.Length - 1],
          Step = minStep,
          UnlimitedValue = UnlimitedSentinel,
          SupportsUnlimited = sorted.Any(v => IsUnlimited(v)),
          ActiveRaw = _control.ActiveValue,
          ActiveIsUnlimited = IsUnlimited(_control.ActiveValue),
          DefaultRaw = _control.DefaultValue,
          DefaultIsUnlimited = IsUnlimited(_control.DefaultValue)
        };
        _info = info;
        error = null;
        return true;
      } catch (Exception ex) {
        error = "XTU WCF 连接失败：" + Flatten(ex);
        Dispose();
        return false;
      }
    }

    public IccMaxXtuApplyResult Apply(decimal target) {
      var result = new IccMaxXtuApplyResult();
      if (!_connected || _channel == null || _info == null || _control.Id == 0) {
        result.Error = "XTU IccMax 后端未初始化";
        return result;
      }

      bool targetUnlimited = IsUnlimited(target);
      if (targetUnlimited) {
        if (!_info.SupportsUnlimited) {
          result.Error = "当前 XTU 不支持无限制 IccMax。";
          return result;
        }
        target = _info.UnlimitedValue;
      } else {
        if (target < _info.MinFinite || target > _info.MaxFinite ||
            Array.BinarySearch(_info.SupportedValues, target) < 0) {
          result.Error = "IccMax 不在 XTU 允许的取值范围内。";
          return result;
        }
      }

      var proposals = new List<XtuTuningProposal> {
        new XtuTuningProposal { Id = _control.Id, Value = target }
      };
      var token = new SdkClientToken { ProcessId = Process.GetCurrentProcess().Id };
      try {
        List<XtuTuningProposalResult> delta;
        bool requiresReboot;
        TuningResult proposed = _channel.ProposeChange(proposals, token, out delta, out requiresReboot, false);
        if (!IsTuningSuccess(proposed, _control.Id)) {
          result.Error = "XTU 拒绝 IccMax 提案：" + DescribeTuning(proposed);
          TryDiscard(token);
          return result;
        }

        TuningResult applied = _channel.ApplyChanges(false, 0, token);
        if (!IsTuningSuccess(applied, _control.Id)) {
          result.Error = "XTU 应用 IccMax 失败：" + DescribeTuning(applied);
          TryDiscard(token);
          return result;
        }

        result.Success = true;
        result.RequiresReboot = requiresReboot;
        bool matched = false;
        string readError = null;
        for (int i = 0; i < 5; i++) {
          try {
            try { _channel.RefreshActiveValuesFromHardwareAccess(); } catch { }
            XtuTuningControl after = _channel.GetControl(_control.Id);
            decimal active = after.ActiveValue;
            bool activeUnlimited = IsUnlimited(active);
            result.ActiveRaw = active;
            result.ActiveIsUnlimited = activeUnlimited;
            if ((targetUnlimited && activeUnlimited) ||
                (!targetUnlimited && !activeUnlimited && active == target)) {
              matched = true;
              break;
            }
          } catch (Exception ex) {
            readError = Flatten(ex);
          }
          Thread.Sleep(100);
        }

        if (!matched) {
          result.Warning = readError != null
            ? "IccMax 已提交，但读回失败：" + readError
            : "IccMax 已提交，但读回值与目标不一致。";
        }
        return result;
      } catch (Exception ex) {
        result.Error = "XTU 写入 IccMax 异常：" + Flatten(ex);
        TryDiscard(token);
        return result;
      }
    }

    private void TryDiscard(SdkClientToken token) {
      try {
        List<XtuTuningProposalResult> ignored;
        _channel.DiscardChanges(token, out ignored);
      } catch { }
    }

    private static bool IsTuningSuccess(TuningResult result, params uint[] controlIds) {
      if (result.GeneralCode == TuningErrorCode.DidNotAttempt) {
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

    public static bool IsUnlimited(decimal value) {
      return value >= UnlimitedThreshold;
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
      _control = default(XtuTuningControl);
      _info = null;
    }
  }
}