using System;
using System.Globalization;
using Hp.Bridge.Client.SDKs.PerformanceControl.DataStructure;
using HP.Omen.Core.Model.Device.Models;
using OmenSuperHub.CpuVoltage;

namespace OmenSuperHub.IccMax {
  /// <summary>
  /// IccMax 路径选择与状态管理：
  /// - Intel 平台：只使用 XTU 的 Processor Core Icc Max，范围与步进取自 XTU 控制项；
  /// - 非 Intel 平台：仅在平台声明支持时使用原有 BIOS WMI 实现。
  /// </summary>
  internal static class IccMaxService {
    public const string UnlimitedConfigValue = "unlimited";

    private static readonly object Sync = new object();
    private static bool? _isIntelPlatform;
    private static volatile IccMaxXtuInfo _xtuInfo;
    private static volatile string _xtuError;
    private static volatile bool _xtuProbed;

    public static IccMaxXtuInfo XtuInfo {
      get { return _xtuInfo; }
    }

    public static string XtuError {
      get { return _xtuError; }
    }

    public static bool XtuProbed {
      get { return _xtuProbed; }
    }

    public static bool IsIntelPlatform() {
      if (_isIntelPlatform.HasValue)
        return _isIntelPlatform.Value;
      bool value;
      try {
        value = PerformanceControlHelper.IsIntelPlatform;
      } catch {
        value = CpuVoltageService.IsIntelCpu();
      }
      _isIntelPlatform = value;
      return value;
    }

    public static bool SupportsWmiIccMax(PlatformSettings settings) {
      if (IsIntelPlatform() || settings == null)
        return false;
      if (settings.UnleashedModeMinIccMax <= 0 ||
          settings.UnleashedModeMaxIccMax <= 0 ||
          settings.UnleashedModeDefaultIccMax <= 0)
        return false;
      try {
        return PerformanceControlHelper.IsIccMaxSupport;
      } catch {
        return false;
      }
    }

    public static bool ProbeXtu(out string error) {
      lock (Sync) {
        _xtuProbed = true;
        using (var backend = new XtuIccMaxBackend()) {
          if (!backend.Connect(out error)) {
            _xtuInfo = null;
            _xtuError = error ?? "XTU 不支持修改 Core Icc Max";
            return false;
          }
          _xtuInfo = backend.Info;
          _xtuError = null;
          error = null;
          return true;
        }
      }
    }

    public static IccMaxXtuApplyResult ApplyXtu(decimal amps) {
      lock (Sync) {
        _xtuProbed = true;
        IccMaxXtuApplyResult result;
        using (var backend = new XtuIccMaxBackend()) {
          string error;
          if (!backend.Connect(out error)) {
            _xtuInfo = null;
            _xtuError = error;
            return new IccMaxXtuApplyResult { Error = error };
          }

          IccMaxXtuInfo info = backend.Info;
          _xtuInfo = info;
          _xtuError = null;

          result = backend.Apply(amps);
          if (result.Success) {
            _xtuInfo = new IccMaxXtuInfo {
              ControlId = info.ControlId,
              SupportedValues = info.SupportedValues,
              MinFinite = info.MinFinite,
              MaxFinite = info.MaxFinite,
              Step = info.Step,
              UnlimitedValue = info.UnlimitedValue,
              SupportsUnlimited = info.SupportsUnlimited,
              ActiveRaw = result.ActiveRaw,
              ActiveIsUnlimited = result.ActiveIsUnlimited,
              DefaultRaw = info.DefaultRaw,
              DefaultIsUnlimited = info.DefaultIsUnlimited
            };
          }
          return result;
        }
      }
    }

    public static bool ApplyWmi(PlatformSettings settings, decimal amps, out string error) {
      error = null;
      if (IsIntelPlatform()) {
        error = "Intel 平台不使用 WMI IccMax";
        return false;
      }
      if (!SupportsWmiIccMax(settings)) {
        error = "当前平台不支持 WMI IccMax";
        return false;
      }
      int value = (int)amps;
      if (amps != value || value < 150 || value > 350) {
        error = "WMI IccMax 必须在 150 ~ 350 A 之间。";
        return false;
      }
      OmenHardware.SetIccMaxByWmi(value);
      return true;
    }

    public static bool TryParseAmps(string text, out decimal amps) {
      amps = 0m;
      if (string.IsNullOrWhiteSpace(text))
        return false;
      string value = text.Trim();
      if (value.EndsWith("A", StringComparison.OrdinalIgnoreCase))
        value = value.Substring(0, value.Length - 1).Trim();
      return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out amps);
    }

    public static string FormatAmps(decimal amps) {
      return decimal.Round(amps, 2).ToString("0.##", CultureInfo.InvariantCulture) + " A";
    }

    public static string FormatNumber(decimal value) {
      return decimal.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
    }

    public static bool IsUnlimitedConfig(string text) {
      return string.Equals((text ?? "").Trim(), UnlimitedConfigValue, StringComparison.OrdinalIgnoreCase);
    }
  }
}