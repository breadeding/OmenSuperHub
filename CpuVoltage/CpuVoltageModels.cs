using System;

#pragma warning disable 0649
namespace OmenSuperHub.CpuVoltage {
  internal enum CpuVoltageBackendKind {
    None,
    Xtu,
    Bios
  }

  internal sealed class CpuVoltageReading {
    public CpuVoltageBackendKind Backend;
    public int Core;
    public int? Cache;
    public int CoreDefault;
    public int? CacheDefault;
    public bool SupportsCache;
    public bool CoreEnabled = true;
    public bool CacheEnabled;
    /// <summary>false 表示读数不是从硬件读取的（保留字段，当前直连后端始终为 true）。</summary>
    public bool ValuesKnown = true;
    public string Error;
  }

  internal sealed class CpuVoltageApplyResult {
    public bool Success;
    public bool RequiresReboot;
    public string Error;
    public string Warning;
    public CpuVoltageReading Reading;
  }

  internal sealed class CpuVoltageTarget {
    public int? Core;
    public int? Cache;

    public bool IsEmpty {
      get { return !Core.HasValue && !Cache.HasValue; }
    }
  }
}
