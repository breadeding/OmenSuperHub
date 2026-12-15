using System;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace OmenSuperHub.CpuVoltage {
  /// <summary>
  /// 降电压统一入口。XTU 直连 XTU3SERVICE；BIOS 不依赖 XTU 或任何插件。
  /// 所有硬件写操作串行化，避免多个菜单动作同时改电压。
  /// </summary>
  internal static class CpuVoltageService {
    private static readonly object Sync = new object();
    private static CpuVoltageBackendKind _backend = CpuVoltageBackendKind.None;
    private static CpuVoltageReading _reading;
    private static XtuWcfBackend _xtu;
    private static BiosVoltageBackend _bios;
    private static string _lastError;
    private static string _xtuError;
    private static bool _probing;

    public static CpuVoltageBackendKind Backend {
      get { lock (Sync) return _backend; }
    }

    public static CpuVoltageReading Reading {
      get { lock (Sync) return _reading; }
    }

    public static string LastError {
      get { lock (Sync) return _lastError; }
    }

    public static string XtuError {
      get { lock (Sync) return _xtuError; }
    }

    /// <summary>
    /// 菜单刷新专用：绝不阻塞 UI 线程。探测/写入期间 Sync 被长时间占用时，
    /// 返回 false，让调用方显示“检测中”而不是在 lock 上卡死。
    /// </summary>
    public static bool TryGetSnapshot(out CpuVoltageBackendKind backend,
                                      out CpuVoltageReading reading,
                                      out string lastError,
                                      out string xtuError) {
      backend = CpuVoltageBackendKind.None;
      reading = null;
      lastError = null;
      xtuError = null;
      if (!System.Threading.Monitor.TryEnter(Sync, 0))
        return false;
      try {
        backend = _backend;
        reading = CloneReading(_reading);
        lastError = _lastError;
        xtuError = _xtuError;
        return true;
      } finally {
        System.Threading.Monitor.Exit(Sync);
      }
    }

    public static bool IsIntelCpu() {
      try {
        string identifier = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
        if (identifier.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0)
          return true;
        using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
          @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false)) {
          string name = key == null ? null : key.GetValue("ProcessorNameString") as string;
          return name != null && name.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
        }
      } catch {
        return false;
      }
    }

    public static bool Probe(bool force, out string error) {
      lock (Sync) {
        error = null;
        if (_probing) {
          error = "正在探测降电压后端";
          return false;
        }
        if (!force && _backend != CpuVoltageBackendKind.None) {
          error = null;
          return true;
        }
        _probing = true;
        try {
          DisposeXtuLocked();
          _xtuError = null;
          _lastError = null;

          if (!IsIntelCpu()) {
            _backend = CpuVoltageBackendKind.None;
            _reading = null;
            _lastError = "当前 CPU 不是 Intel，降电压不可用";
            return false;
          }

          var xtu = new XtuWcfBackend();
          string xtuError;
          if (xtu.Probe(out xtuError)) {
            CpuVoltageReading xtuReading = xtu.Read(out xtuError);
            if (xtuReading != null) {
              _xtu = xtu;
              _backend = CpuVoltageBackendKind.Xtu;
              _reading = xtuReading;
              return true;
            }
            xtuError = string.IsNullOrEmpty(xtuError)
              ? "XTU 控制项不可用"
              : xtuError;
          }
          _xtuError = xtuError;
          xtu.Dispose();
          Logger.Error("CPU 降电压：XTU 直连不可用，尝试 BIOS：" + xtuError);

          var bios = new BiosVoltageBackend();
          string biosError;
          if (bios.Initialize(out biosError)) {
            CpuVoltageReading biosReading = bios.Read(out biosError);
            if (biosReading != null) {
              _bios = bios;
              _backend = CpuVoltageBackendKind.Bios;
              _reading = biosReading;
              return true;
            }
          }
          _backend = CpuVoltageBackendKind.None;
          _reading = null;
          _lastError = BuildNoBackendError(xtuError, biosError);
          return false;
        } finally {
          _probing = false;
        }
      }
    }

    public static bool RefreshReading(out string error) {
      lock (Sync) {
        error = null;
        if (_backend == CpuVoltageBackendKind.None)
          return Probe(false, out error);
        if (_backend == CpuVoltageBackendKind.Xtu) {
          if (_xtu == null) {
            error = "XTU 后端已释放";
            return false;
          }
          CpuVoltageReading reading = _xtu.Read(out error);
          if (reading == null) return false;
          _reading = reading;
          return true;
        }
        if (_bios == null) {
          error = "BIOS 后端已释放";
          return false;
        }
        CpuVoltageReading biosReading = _bios.Read(out error);
        if (biosReading == null) return false;
        _reading = biosReading;
        return true;
      }
    }

    public static CpuVoltageApplyResult Apply(CpuVoltageTarget target) {
      var result = new CpuVoltageApplyResult();
      if (target == null || target.IsEmpty) {
        result.Success = true;
        return result;
      }
      lock (Sync) {
        if (_backend == CpuVoltageBackendKind.None) {
          string probeError;
          if (!Probe(false, out probeError)) {
            result.Error = probeError ?? _lastError ?? "没有可用的降电压后端";
            return result;
          }
        }

        if ((target.Core.HasValue && (target.Core.Value < -100 || target.Core.Value > 0)) ||
            (target.Cache.HasValue && (target.Cache.Value < -100 || target.Cache.Value > 0))) {
          result.Error = "电压偏移必须在 -100 ~ 0 mV 之间。";
          return result;
        }

        if (_backend == CpuVoltageBackendKind.Bios) {
          if (!target.Core.HasValue) {
            result.Error = target.Cache.HasValue
              ? "BIOS 路径不能设置 Cache 电压，需要 XTU 后端。"
              : "BIOS 路径需要 Core 电压目标。";
            return result;
          }
          if (_bios == null) {
            result.Error = "BIOS 后端已释放";
            return result;
          }
          result = _bios.Apply(target.Core, null);
          if (result.Success) {
            if (target.Cache.HasValue)
              result.Warning = AppendWarning(result.Warning,
                "当前使用 BIOS 后端，Cache 电压未写入（需要 XTU）。");
            if (result.Reading != null)
              _reading = result.Reading;
          }
          return result;
        }

        if (_backend == CpuVoltageBackendKind.Xtu) {
          if (_xtu == null) {
            result.Error = "XTU 后端已释放";
            return result;
          }
          int? cacheTarget = target.Cache;
          bool skippedCache = false;
          if (cacheTarget.HasValue && (_reading == null || !_reading.SupportsCache || !_reading.CacheEnabled)) {
            cacheTarget = null;
            skippedCache = true;
          }
          if (!target.Core.HasValue && !cacheTarget.HasValue) {
            result.Error = "当前 XTU 没有可用的 Cache 电压控制项。";
            return result;
          }
          result = _xtu.Apply(target.Core, cacheTarget);
          if (result.Success) {
            if (skippedCache)
              result.Warning = AppendWarning(result.Warning,
                "当前 XTU 没有可用的 Cache 电压控制项，Cache 设置已跳过。");
            if (result.Reading != null)
              _reading = result.Reading;
          }
          return result;
        }

        result.Error = "没有可用的降电压后端";
        return result;
      }
    }

    public static void ApplyFromConfigAsync() {
      int? core = ParseOffset(Program.cpuVoltageCore);
      int? cache = ParseOffset(Program.cpuVoltageCache);
      if (!core.HasValue && !cache.HasValue)
        return;
      if (Program.cpuVoltageWarned != 1) {
        Logger.Info("CPU 降电压：已有保存值，但尚未确认风险提示，启动时不自动写入。");
        return;
      }
      Task.Run(() => {
        try {
          var target = new CpuVoltageTarget { Core = core, Cache = cache };
          CpuVoltageApplyResult result = Apply(target);
          if (result.Success)
            Logger.Info($"CPU 降电压：已应用 Core={FormatOffset(core)} Cache={FormatOffset(cache)}" +
              (result.RequiresReboot ? "；需要重启后生效" : ""));
          else
            Logger.Error("CPU 降电压：应用失败：" + result.Error);
        } catch (Exception ex) {
          Logger.Error("CPU 降电压：应用异常：" + ex.Message);
        }
      });
    }

    public static void Shutdown() {
      if (!System.Threading.Monitor.TryEnter(Sync, 5000)) {
        Logger.Info("CPU 降电压：退出时探测/写入仍未结束，跳过等待。");
        return;
      }
      try {
        DisposeXtuLocked();
        _backend = CpuVoltageBackendKind.None;
        _reading = null;
      } finally {
        System.Threading.Monitor.Exit(Sync);
      }
    }

    public static int? ParseOffset(string value) {
      if (string.IsNullOrWhiteSpace(value))
        return null;
      string text = value.Trim();
      if (string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
        return null;
      text = text.Replace("mV", "").Replace("MV", "").Trim();
      int parsed;
      if (!int.TryParse(text, out parsed))
        return null;
      return parsed;
    }

    public static string FormatOffset(int? value) {
      return value.HasValue ? value.Value + " mV" : "null";
    }

    private static void DisposeXtuLocked() {
      try { _xtu?.Dispose(); } catch { }
      _xtu = null;
    }

    private static CpuVoltageReading CloneReading(CpuVoltageReading source) {
      if (source == null)
        return null;
      return new CpuVoltageReading {
        Backend = source.Backend,
        Core = source.Core,
        Cache = source.Cache,
        CoreDefault = source.CoreDefault,
        CacheDefault = source.CacheDefault,
        SupportsCache = source.SupportsCache,
        CoreEnabled = source.CoreEnabled,
        CacheEnabled = source.CacheEnabled,
        ValuesKnown = source.ValuesKnown,
        Error = source.Error
      };
    }

    private static string BuildNoBackendError(string xtuError, string biosError) {
      string text = "BIOS 与 XTU 均不可用。";
      if (!string.IsNullOrEmpty(xtuError))
        text += " XTU：" + xtuError + "。";
      if (!string.IsNullOrEmpty(biosError))
        text += " BIOS：" + biosError + "。";
      return text;
    }

    private static string AppendWarning(string current, string extra) {
      if (string.IsNullOrEmpty(current))
        return extra;
      if (string.IsNullOrEmpty(extra))
        return current;
      return current + "\r\n" + extra;
    }
  }
}
