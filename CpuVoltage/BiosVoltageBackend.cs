using System;

namespace OmenSuperHub.CpuVoltage {
  /// <summary>
  /// HP BIOS 的 Intel OC WMI 后端。命令 0x20008 / BIOS ID 3。
  /// 该路径不依赖 XTU 或任何支持包，但要求 BIOS 的 Intel OC 初始化成功。
  /// BIOS 的 Core 与 Cache 映射到同一个 ID，因此只能控制 Core。
  /// </summary>
  internal sealed class BiosVoltageBackend {
    private const uint Command = 0x20008;
    private const byte BiosId = 3;
    private const uint CmdInitialize = 53;
    private const uint CmdRead = 54;
    private const uint CmdWrite = 55;

    private bool _initialized;

    public bool Initialize(out string error) {
      error = null;
      byte[] result = OmenHardware.SendOmenBiosWmiEx(
        CmdInitialize, new byte[4], 128, Command, out uint returnCode, out error);
      if (result == null || result.Length < 3) {
        if (string.IsNullOrEmpty(error))
          error = "BIOS Intel OC 初始化无返回";
        _initialized = false;
        return false;
      }
      // 实测：data[2] 为 1 或 2 表示 Intel OC 可用。
      if (result[2] != 1 && result[2] != 2) {
        error = $"BIOS Intel OC 不可用（状态 {result[2]}，rwReturnCode=0x{returnCode:X2}）";
        _initialized = false;
        return false;
      }
      _initialized = true;
      return true;
    }

    public CpuVoltageReading Read(out string error) {
      error = null;
      if (!_initialized && !Initialize(out error))
        return null;

      byte[] input = new byte[4];
      input[0] = 0;
      input[1] = BiosId;
      input[2] = 0;
      input[3] = 0;

      byte[] data = OmenHardware.SendOmenBiosWmiEx(
        CmdRead, input, 128, Command, out uint returnCode, out error);
      if (data == null || data.Length < 9) {
        if (string.IsNullOrEmpty(error))
          error = "BIOS 读取降电压返回数据不完整";
        return null;
      }

      int core = DecodeSigned(data, 2, 3);
      int minAbs = (data[5] << 8) | data[6];
      int maxAbs = (data[7] << 8) | data[8];
      if (maxAbs <= 0) maxAbs = 100;

      return new CpuVoltageReading {
        Backend = CpuVoltageBackendKind.Bios,
        Core = core,
        Cache = null,
        CoreDefault = 0,
        CacheDefault = null,
        SupportsCache = false,
        CoreEnabled = true,
        CacheEnabled = false,
        Error = null
      };
    }

    public CpuVoltageApplyResult Apply(int? core, int? cache) {
      var result = new CpuVoltageApplyResult();
      if (!core.HasValue) {
        result.Error = cache.HasValue
          ? "BIOS 路径不能单独设置 Cache 电压，需要 XTU 后端。"
          : "没有要写入的电压值。";
        return result;
      }
      if (core.Value < -100 || core.Value > 0) {
        result.Error = "电压偏移必须在 -100 ~ 0 mV 之间。";
        return result;
      }

      byte[] input = new byte[128];
      input[0] = 0;
      input[1] = BiosId;
      input[2] = (byte)(core.Value < 0 ? 0 : 1);
      int abs = Math.Abs(core.Value);
      input[3] = (byte)((abs >> 8) & 0xFF);
      input[4] = (byte)(abs & 0xFF);

      string error;
      byte[] writeResult = OmenHardware.SendOmenBiosWmiEx(
        CmdWrite, input, 4, Command, out uint returnCode, out error);
      if (writeResult == null) {
        result.Error = "BIOS 写入失败：" + (error ?? "未知错误");
        return result;
      }

      // 写入后读回确认，避免把“命令返回成功”当成“电压已生效”。
      CpuVoltageReading after = Read(out error);
      if (after == null) {
        result.Error = "BIOS 写入后读回失败：" + (error ?? "未知错误");
        return result;
      }
      if (after.Core != core.Value) {
        result.Error = $"BIOS 写入后读回不一致：目标 {core.Value} mV，实际 {after.Core} mV。";
        result.Reading = after;
        return result;
      }

      if (cache.HasValue)
        result.Warning = "BIOS 路径不支持独立 Cache 电压，本次只写入了 Core。";

      result.Success = true;
      result.RequiresReboot = true;
      result.Reading = after;
      return result;
    }

    private static int DecodeSigned(byte[] data, int signIndex, int valueIndex) {
      bool positive = data[signIndex] != 0;
      int abs = (data[valueIndex] << 8) | data[valueIndex + 1];
      return positive ? abs : -abs;
    }
  }
}
