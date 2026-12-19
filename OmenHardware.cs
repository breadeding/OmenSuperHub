using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using HP.Omen.Core.Common.PowerControl.Enum;
using HP.Omen.Core.Common.WMI;
using HP.Omen.Core.Model.Device.Models;
using static HP.Omen.Core.Model.Device.Models.GraphicsSwitcherHelper;

namespace OmenSuperHub {
  internal class OmenHardware {
    private static bool? _isGamingProduct;
    public static string Validation(string displayName) {
      if (IsGamingProduct(displayName)) {
        return Strings.ValidationGamingProduct;
      } else {
        if (DeviceModel.IsOldOmenProduct) {
          return Strings.ValidationOldOmenProduct;
        } else if (DeviceModel.IsHP) {
          return Strings.ValidationUnsupportedHPProduct;
        } else {
          return Strings.ValidationUnsupported;
        }
      }
    }

    public static bool IsGamingProduct(string displayName) {
      if (!_isGamingProduct.HasValue) {
        _isGamingProduct = false;

        if (displayName.Contains("OMEN")) {
          _isGamingProduct = true;
        } else {
          if (DeviceModel.FeatureByte.Contains("7K") && DeviceModel.FeatureByte.Contains("fd")) {
            if (displayName.Contains("PAVILION") || displayName.Contains("VICTUS")) {
              _isGamingProduct = true;
            }
          } else if (displayName.Contains("VICTUS")) {
            _isGamingProduct = true;
          }
        }
      }
      return _isGamingProduct.Value;
    }

    /// <summary>
    /// 判断 PawnIO 驱动是否正在运行
    /// </summary>
    public static bool IsPawnIOInstalled() {
      var result = GpuAppManager.ExecuteCommand("sc query PawnIO");
      if (result.ExitCode != 0)
        return false;
      else return true;
    }

    /// <summary>
    /// 获取 PawnIO 驱动的详细状态（如 RUNNING, STOPPED, 或 Not found）
    /// </summary>
    public static string GetPawnIOState() {
      var result = GpuAppManager.ExecuteCommand("sc query PawnIO");
      if (result.ExitCode != 0)
        return "Not found";

      var lines = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
      foreach (var line in lines) {
        if (line.IndexOf("STATE", StringComparison.OrdinalIgnoreCase) >= 0) {
          // 典型格式: "STATE              : 4  RUNNING"
          var parts = line.Split(new[] { ':' }, 2);
          if (parts.Length == 2) {
            var statePart = parts[1].Trim();
            // 提取最后一个空格分隔的部分（即状态单词）
            var stateWords = statePart.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (stateWords.Length > 0)
              return stateWords[stateWords.Length - 1]; // 返回 "RUNNING" 或 "STOPPED"
          }
        }
      }
      return "Unknown";
    }

    // 获取系统设计数据（128字节），包含硬件能力、传感器、热策略等
    public static byte[] GetSystemDesignData() {
      return SendOmenBiosWmi(0x28, new byte[] { 0x00, 0x00, 0x00, 0x00 }, 128);
    }

    // 提取适配器功率
    public static int GetAdapterPower() {
      byte[] data = GetSystemDesignData();
      if (data == null || data.Length < 2) {
        return -1;
      }
      return data[0] | (data[1] << 8);
    }

    // 解析并输出 SystemDesignData (128字节) 的关键比特位含义
    public static void PrintSystemDesignData() {
      byte[] data = GetSystemDesignData();
      if (data == null || data.Length < 12) {
        Logger.Error("[ERROR] SystemDesignData 获取失败或长度不足");
        return;
      }

      Console.WriteLine("========== System Design Data 解析 ==========");
      Console.WriteLine($"完整数据: {BitConverter.ToString(data)}");
      Console.WriteLine();

      // --- 字节 [0]-[1]: 适配器功率 (来自 PowerControlHelper) ---
      int adapterPower = data[0] | (data[1] << 8);
      Console.WriteLine($"[0]-[1] 出厂适配器额定功率 = {adapterPower} W");
      Console.WriteLine(adapterPower >= 200 ? "  → 支持 BIOS 性能模式 (IsBiosPerformanceModeSupport)" : "  → 不支持 BIOS 性能模式");
      Console.WriteLine(adapterPower >= 280 ? "  → 支持 TGP/PPAB 功能" : "  → 不支持 TGP/PPAB");
      Console.WriteLine();

      // --- 字节 [2]: 保留 ---
      Console.WriteLine($"[2] (保留) = 0x{data[2]:X2}");
      Console.WriteLine();

      // --- 字节 [3]: 热策略版本 ---
      Console.WriteLine($"[3] ThermalPolicyVersion = {data[3]}");
      Console.WriteLine(data[3] == 1 ? "  → V1 (BIOS 性能控制)" : "  → V0 (Legacy)");
      Console.WriteLine();

      // --- 字节 [4]: 平台特性标识 ---
      byte b4 = data[4];
      Console.WriteLine($"[4] 平台特性 = 0x{b4:X2} ({Convert.ToString(b4, 2).PadLeft(8, '0')})");
      Console.WriteLine($"  Bit 0 (SwFanControl)              : {(b4 & 0x01) != 0}");
      Console.WriteLine($"  Bit 1 (TurboMode/Extreme支持)     : {(b4 & 0x02) != 0}");
      Console.WriteLine($"  Bit 2 (Extreme解锁)               : {(b4 & 0x04) != 0}");
      Console.WriteLine($"  Bit 3 (BIOS掌管控温)              : {(b4 & 0x08) != 0}");
      Console.WriteLine($"  Bit 4 (TwoBytePL4Support)         : {(b4 & 0x10) != 0}");
      Console.WriteLine($"  Bit 5 (待验证)                    : {(b4 & 0x20) != 0}");
      Console.WriteLine($"  Bit 6                             : {(b4 & 0x40) != 0}");
      Console.WriteLine($"  Bit 7                             : {(b4 & 0x80) != 0}");

      // 补充上述位的业务含义
      Console.WriteLine($"  → 软件风扇控制 (Bit0)      : {((b4 & 0x01) != 0 ? "是" : "否")}");
      Console.WriteLine($"  → 支持狂暴模式 (Bit1)      : {((b4 & 0x02) != 0 ? "是" : "否")}");
      Console.WriteLine($"  → 极限模式已解锁 (Bit2)    : {((b4 & 0x04) != 0 ? "是" : "否")}");
      Console.WriteLine($"  → BIOS完全掌管控温 (Bit3)  : {((b4 & 0x08) != 0 ? "是" : "否")}");
      Console.WriteLine($"  → 双字节 PL4 支持 (Bit4)   : {((b4 & 0x10) != 0 ? "是" : "否")}");
      Console.WriteLine();

      // --- 字节 [5]: PL4 默认值 ---
      Console.WriteLine($"[5] PL4_Default = {data[5]}W (单字节模式)");
      Console.WriteLine();

      // --- 字节 [6]: 超频与硬件支持 ---
      byte b6 = data[6];
      Console.WriteLine($"[6] 超频支持 = 0x{b6:X2} ({Convert.ToString(b6, 2).PadLeft(8, '0')})");
      Console.WriteLine($"  Bit 0 (BIOSDefinedOC_AMD)    : {(b6 & 0x01) != 0}");
      Console.WriteLine($"  Bit 1                        : {(b6 & 0x02) != 0}");
      Console.WriteLine($"  Bit 2                        : {(b6 & 0x04) != 0}");
      Console.WriteLine($"  Bit 3                        : {(b6 & 0x08) != 0}");
      Console.WriteLine($"  Bit 4                        : {(b6 & 0x10) != 0}");
      Console.WriteLine($"  Bit 5                        : {(b6 & 0x20) != 0}");
      Console.WriteLine($"  Bit 6                        : {(b6 & 0x40) != 0}");
      Console.WriteLine($"  Bit 7                        : {(b6 & 0x80) != 0}");
      Console.WriteLine($"  => AMD BIOS 定义超频 (Bit0) : {((b6 & 0x01) != 0 ? "是" : "否")}");
      Console.WriteLine();

      // --- 字节 [7]: 图形模式支持标记 ---
      Console.WriteLine($"[7] 图形模式支持标记 = 0x{data[7]:X2}");
      Console.WriteLine();

      // --- 字节 [8]: Default Concurrent TDP ---
      Console.WriteLine($"[8] DefaultConcurrentTdp = {data[8]} (TPP 最小值)");
      Console.WriteLine($"  → 取自 PerformanceControlHelper.DefaultConcurrentTdp");
      Console.WriteLine();

      // --- 字节 [9]: 负载线支持级别 ---
      byte b9 = data[9];
      int loadLineLevels = b9 & 0x0F;
      int defaultLoadLine = (b9 & 0xF0) >> 4;
      Console.WriteLine($"[9] LoadLine 信息 = 0x{b9:X2} ({Convert.ToString(b9, 2).PadLeft(8, '0')})");
      Console.WriteLine($"  LoadLineSupportLevels (低4位) : {loadLineLevels}");
      Console.WriteLine($"  DefaultLoadLine (高4位)       : {defaultLoadLine}");
      Console.WriteLine();

      // --- 字节 [10]: 传感器能力，但是为0也可能能获取传感器值 ---
      byte b10 = data[10];
      Console.WriteLine($"[10] 传感器能力 = 0x{b10:X2} ({Convert.ToString(b10, 2).PadLeft(8, '0')})");
      Console.WriteLine($"  Bit 0 (IR_Sensor)            : {(b10 & 0x01) != 0}");
      Console.WriteLine($"  Bit 1 (Ambient_Sensor)       : {(b10 & 0x02) != 0}");
      Console.WriteLine($"  Bit 2 (PCH_Sensor)           : {(b10 & 0x04) != 0}");
      Console.WriteLine($"  Bit 3 (VR_Sensor)            : {(b10 & 0x08) != 0}");
      Console.WriteLine($"  Bit 4                        : {(b10 & 0x10) != 0}");
      Console.WriteLine($"  Bit 5                        : {(b10 & 0x20) != 0}");
      Console.WriteLine($"  Bit 6                        : {(b10 & 0x40) != 0}");
      Console.WriteLine($"  Bit 7                        : {(b10 & 0x80) != 0}");
      Console.WriteLine($"  => IR 传感器 (Bit0)          : {((b10 & 0x01) != 0 ? "是" : "否")}");
      Console.WriteLine($"  => 环境传感器 (Bit1)        : {((b10 & 0x02) != 0 ? "是" : "否")}");
      Console.WriteLine($"  => PCH 传感器 (Bit2)      : {((b10 & 0x04) != 0 ? "是" : "否")}");
      Console.WriteLine($"  => VR 传感器 (Bit3)         : {((b10 & 0x08) != 0 ? "是" : "否")}");
      Console.WriteLine();

      // --- 字节 [11]: 热键与其它功能 ---
      byte b11 = data[11];
      Console.WriteLine($"[11] 热键与功能 = 0x{b11:X2} ({Convert.ToString(b11, 2).PadLeft(8, '0')})");
      Console.WriteLine($"  Bit 0 (Hotkey_FnP)           : {(b11 & 0x01) != 0}");
      Console.WriteLine($"  Bit 1 (Hotkey_FnF1)          : {(b11 & 0x02) != 0}");
      Console.WriteLine($"  Bit 2                        : {(b11 & 0x04) != 0}");
      Console.WriteLine($"  Bit 3                        : {(b11 & 0x08) != 0}");
      Console.WriteLine($"  Bit 4                        : {(b11 & 0x10) != 0}");
      Console.WriteLine($"  Bit 5                        : {(b11 & 0x20) != 0}");
      Console.WriteLine($"  Bit 6                        : {(b11 & 0x40) != 0}");
      Console.WriteLine($"  Bit 7                        : {(b11 & 0x80) != 0}");
      Console.WriteLine($"  => Fn+P 热键 (Bit0)          : {((b11 & 0x01) != 0 ? "是" : "否")}");
      Console.WriteLine($"  => Fn+F1 热键 (Bit1)         : {((b11 & 0x02) != 0 ? "是" : "否")}");
      Console.WriteLine();

      // --- 后续字节（12-127）：可能包含 OEM 字符串、UI 数据等 ---
      Console.WriteLine("[12-127] 额外数据:");
      for (int i = 12; i < data.Length && i < 32; i++)  // 仅打印前 32 字节以减少输出
      {
        Console.Write($"0x{data[i]:X2} ");
      }
      Console.WriteLine(Environment.NewLine);
      Console.WriteLine("=============================================");
    }

    /// <summary>
    /// 获取当前显卡模式（指BIOS中的设置）
    /// </summary>
    public static GraphicsSwitcherMode GetGfxMode() {
      byte[] result = SendOmenBiosWmi(82, new byte[4] { 0, 0, 0, 0 }, 4, 1);
      if (result != null && result.Length > 0) {
        int modeValue = result[0] & 0x7F; // 忽略最高位（可能是状态位）
        if (modeValue >= 0 && modeValue <= 3)
          return (GraphicsSwitcherMode)modeValue;
      }
      return GraphicsSwitcherMode.Unknown;
    }

    /// <summary>
    /// 设置显卡模式
    /// </summary>
    /// <param name="mode">目标模式</param>
    /// <param name="dynamicSwitch">是否为动态切换（DDS，无需重启）</param>
    /// <returns>true 表示命令发送成功</returns>
    public static bool SetGfxMode(GraphicsSwitcherMode mode, bool dynamicSwitch = false) {
      byte modeByte = (byte)mode;
      // 如果是动态切换且支持 DDS，设置 bit7
      if (dynamicSwitch)
        modeByte |= 0x80;

      byte[] data = new byte[4] { modeByte, 0, 0, 0 };
      byte[] result = SendOmenBiosWmi(82, data, 0, 2);
      return result != null; // 写操作输出为0，成功时不返回数据
    }

    /// <summary>
    /// 检查支持的模式（若需要）
    /// 优先从系统设计数据字节[7]获取，失败时回退到旧版检测
    /// </summary>
    public static byte GetSupportedGfxModes() {
      // 尝试从系统设计数据获取
      byte[] designData = GetSystemDesignData();
      if (designData != null && designData.Length > 7 && designData[7] != 0)
        return designData[7];

      // 回退到旧版检测：读取命令1, 82的返回码
      byte[] result = SendOmenBiosWmi(82, null, 4, 1);
      if (result != null && result.Length > 0) {
        int code = result[0];
        if (code != 3 && code != 4) // 3=无效命令, 4=无效命令类型
          return 6; // 6 = 支持 legacy 模式
      }
      return 0; // 不支持
    }

    public static bool IsLoadLineSupported() {
      byte[] data = GetSystemDesignData();
      if (data == null || data.Length < 10)
        return false;

      byte b9 = data[9];
      int levels = b9 & 0x0F;           // 低 4 位：支持的级别数
      int defaultLL = (b9 >> 4) & 0x0F; // 高 4 位：默认级别

      return levels > 0 && defaultLL > 0;
    }

    public static int GetLoadLineSupportLevels() {
      byte[] data = GetSystemDesignData();
      if (data == null || data.Length < 10)
        return 0;

      return data[9] & 0x0F;
    }

    // 设置 LoadLine（负载线校准）级别,level 取值范围取决于平台，通常为 1 ~ LoadLineSupportLevels
    public static void SetLoadLine(int level) {
      byte[] inputData = new byte[128];
      inputData[0] = 0;
      inputData[1] = 13;        // 子命令：LoadLine 操作
      inputData[2] = (byte)level;
      SendOmenBiosWmi(0x37, inputData, 0); // 0x37 = commandType 55
    }

    // 获取当前 LoadLine 级别
    public static int GetLoadLine() {
      byte[] inputData = new byte[4];
      inputData[0] = 0;
      inputData[1] = 13;        // 子命令：LoadLine 读取
      byte[] result = SendOmenBiosWmi(0x37, inputData, 4);
      if (result != null && result.Length > 2) {
        return result[2];     // 返回值第3字节为当前级别
      }
      return -1;                // 失败或无支持返回 -1
    }

    // 通过 WMI 设置 IccMax（CPU 电流限制，单位安培）
    public static void SetIccMaxByWmi(decimal iccMaxAmpere) {
      byte[] inputData = new byte[128];
      inputData[0] = 0;
      inputData[1] = 15;        // 子命令：IccMax 操作
      inputData[2] = (byte)((int)iccMaxAmpere & 0xFF);
      inputData[3] = (byte)(((int)iccMaxAmpere >> 8) & 0xFF);
      SendOmenBiosWmi(0x37, inputData, 0);
    }

    /// <summary>
    /// 根据传感器索引获取温度（摄氏度）
    /// </summary>
    /// <param name="sensorIndex">
    /// 传感器索引：
    /// 0 - IR 传感器（主板/系统内部温度，部分新机型会映射为环境传感器）
    /// 1 - 环境传感器（机箱内空气温度）
    /// 2 - PCH 芯片温度
    /// 3 - VR（电压调节模块）温度
    /// </param>
    /// <returns>温度值（℃），失败或传感器无效时返回 -1</returns>
    public static int GetSensorTemperature(byte sensorIndex) {
      byte[] input = new byte[4];
      input[0] = sensorIndex;   // 其余字节自动为 0

      // commandType = 35 (0x23), 返回 4 字节
      byte[] result = SendOmenBiosWmi(0x23, input, 4);

      if (result != null && result.Length > 0) {
        return result[0];
      }

      return -1;
    }

    // 通过环境传感器温度来预估CPU温度
    public static float GetFittingTemperature() {
      float temp = GetSensorTemperature(1);
      if (temp < 25) return temp;
      else return temp * 1.2f - 5;
    }

    /// <param name="ocp">输出：是否触发过流保护 (Bit 0)</param>
    /// <param name="otp">输出：是否触发过温保护 (Bit 1)</param>
    /// <returns>true：成功读取并解析；false：WMI 通信失败</returns>
    public static bool GetFanCount(out bool ocp, out bool otp) {
      ocp = false;
      otp = false;

      byte[] result = SendOmenBiosWmi(0x10, new byte[] { 0x00, 0x00, 0x00, 0x00 }, 4);

      if (result == null || result.Length < 2)
        return false;   // 通信失败或返回数据不足

      byte protectionByte = result[1];
      ocp = (protectionByte & 0x01) != 0;    // Bit 0 : OCP
      otp = (protectionByte & 0x02) != 0;    // Bit 1 : OTP

      return true;
    }

    public static List<int> GetFanLevel() {
      // Send command to retrieve fan speed
      List<int> fanSpeedNow = new List<int> { 0, 0, 0 };
      byte[] fanLevel = SendOmenBiosWmi(0x2D, new byte[] { 0x00, 0x00, 0x00, 0x00 }, 128);
      if (fanLevel != null) {
        if (fanLevel.Length >= 3) {
          fanSpeedNow[0] = fanLevel[0];
          fanSpeedNow[1] = fanLevel[1];
          fanSpeedNow[2] = fanLevel[2];
        }
        else {
          Logger.Error($": GetFanLevel:- Failed: Error  length={fanLevel.Length}");
        }
      }
      return fanSpeedNow;
    }

    public static byte[] GetFanTable() {
      // 0x19-0x34?
      return SendOmenBiosWmi(0x2F, new byte[] { 0x00, 0x00, 0x00, 0x00 }, 128);
    }

    /// <summary>
    /// 风扇类型枚举（参考 OG H 中的定义，实际值由 BIOS 返回）
    /// </summary>
    public enum FanType {
      Unsupported = 0,
      Cpu = 1,
      Gpu = 2,
      Exhaust = 3,          // 排气风扇
      Pump = 4,             // 水冷泵
      Intake = 5,           // 进风风扇
      Vrm = 6,              // VRM 风扇
      LightingBoard = 100,  // 灯控板风扇，0x00000064
    }

    private static readonly object fanTypeCacheLock = new object();
    private static List<FanType> cachedFanTypes;
    private static List<bool> cachedFanCapabilities;

    /// <summary>
    /// 获取风扇类型和能力位（与 OGH 源码逻辑一致）。成功结果在进程内缓存，
    /// 调用方获得副本以避免修改缓存；查询失败时不缓存，后续调用仍可重试。
    /// </summary>
    /// <param name="types">输出：风扇类型列表，按索引顺序对应物理风扇</param>
    /// <param name="capabilities">输出：能力位列表，例如是否支持逆转除尘（CleanCreek）</param>
    public static void GetFanType(out List<FanType> types, out List<bool> capabilities) {
      lock (fanTypeCacheLock) {
        if (cachedFanTypes == null) {
          if (!TryQueryFanType(out types, out capabilities))
            return;
          cachedFanTypes = types;
          cachedFanCapabilities = capabilities;
        }
        types = new List<FanType>(cachedFanTypes);
        capabilities = new List<bool>(cachedFanCapabilities);
      }
    }

    private static bool TryQueryFanType(out List<FanType> types, out List<bool> capabilities) {
      types = new List<FanType>();
      capabilities = new List<bool>();

      byte[] inputData = new byte[4] { 0, 0, 0, 0 };
      byte[] sync = SendOmenBiosWmi(44, inputData, 128, 0x20008);
      if (sync == null || sync.Length == 0)
        return false;

      for (int i = 0; i < 4; i++) {
        int low = sync[i] & 0x0F;
        int high = (sync[i] & 0xF0) >> 4;
        types.Add((FanType)low);
        types.Add((FanType)high);
      }
      if (types.Count > 0)
        types.RemoveAt(types.Count - 1);

      for (int bit = 0; bit < 16; bit++) {
        int byteIndex = 8 + (bit / 8);
        if (byteIndex >= sync.Length) break;
        bool hasCapability = ((sync[byteIndex] >> (bit % 8)) & 1) != 0;
        capabilities.Add(hasCapability);
      }
      return true;
    }

    /// <summary>
    /// 判断设备是否支持三个风扇（即第三个风扇类型不为 Unsupported）
    /// </summary>
    public static bool IsThreeFanSupported() {
      GetFanType(out var types, out _);
      return types.Count > 2 && types[2] != FanType.Unsupported;
    }

    /// <summary>
    /// 判断是否支持新版 BIOS 清洁功能（逆转除尘）
    /// </summary>
    /// <returns>true 表示支持新版清洁</returns>
    public static bool IsCleanCreekSupported() {
      GetFanType(out var fanTypes, out var capabilities);
      // 获取每个风扇是否支持清洁（逆转除尘）的布尔列表，索引顺序与风扇物理顺序一致，true 表示支持清洁。
      // capabilities 列表可能包含多于风扇数量的位，但通常我们只关心前 fanTypes.Count 个
      if (capabilities.Count > fanTypes.Count)
        capabilities = capabilities.Take(fanTypes.Count).ToList();
      
      return capabilities.Any(supported => supported);
    }

    /// <summary>
    /// 判断是否支持旧版 WMI 清洁功能
    /// </summary>
    /// <returns>true 表示支持旧版清洁</returns>
    public static bool IsLegacyCleanCreekSupported() {
      // 1. 判断是否为旧版平台（IsLegacyV2Support）
      //    简化方法：检查是否不支持新版清洁且系统设计数据中无新版温度阈值
      //    或者根据平台特征（如 Pavilion Gaming 或特定 SSID）判断
      if (IsCleanCreekSupported()) // 新版支持时通常旧版不可用
        return false;

      byte[] result = SendOmenBiosWmi(44, null, 4, 1);
      if (result == null || result.Length < 1)
        return false;

      // 3. 检查第 0 字节的第 5 位 (0x20)
      return (result[0] & 0x20) != 0;
    }

    /// <summary>
    /// 旧版清洁：按官方 TriggerLegacyCleanCreek 路径触发或停止反转除尘。
    /// </summary>
    /// <param name="enable">true: 启动反转；false: 停止反转</param>
    /// <returns>是否成功</returns>
    public static bool SetLegacyCleanCreek(bool enable) {
      // 1. 读取当前状态（command=1, commandType=44，无输入，输出4字节）
      byte[] state = SendOmenBiosWmi(44, null, 4, 1);
      if (state == null || state.Length < 4)
        return false;

      // 2. Trigger 路径始终设置 bit1，再通过 bit7 控制反转方向
      state[3] |= 0x02;
      if (enable)
        state[3] |= 0x80;
      else
        state[3] &= 0x7F;

      // 3. 写回状态（command=2, commandType=44）
      byte[] result = SendOmenBiosWmi(44, state, 0, 2);
      return result != null;
    }

    public static bool SetFanLevel(int fanSpeed1, int fanSpeed2, bool fan3 = false, bool fanClean = false) {
      byte[] data = new byte[fan3 ? 3 : 2];
      if (fanClean) {
        GetFanType(out var types, out var Capabilities);
        var caps = Capabilities.Take(types.Count).ToList();
        data[0] = (byte)(caps[0] ? fanSpeed1 + 128 : fanSpeed1);
        data[1] = (byte)(caps[1] ? fanSpeed2 + 128 : fanSpeed2);
        if (fan3) {
          int fan3Speed = (fanSpeed1 + fanSpeed2) / 2;
          data[2] = (byte)(caps[2] ? fan3Speed + 128 : fan3Speed);
        }
      } else {
        data[0] = (byte)fanSpeed1;
        data[1] = (byte)fanSpeed2;
        if (fan3) {
          data[2] = (byte)((fanSpeed1 + fanSpeed2) / 2);
        }
      }
      return SendOmenBiosWmi(0x2E, data, 0) != null;
    }

    public enum PerformanceModeOnUI {
      Default,
      Performance,
      Cool,
      Quiet,
      Extreme,
      Balance,
      Eco,
      Unleash
    }

    public static readonly Dictionary<PerformanceModeOnUI, string> ModeNames =
    new Dictionary<PerformanceModeOnUI, string>
    {
        { PerformanceModeOnUI.Default, "均衡模式" },
        { PerformanceModeOnUI.Performance, "狂暴模式" },
        { PerformanceModeOnUI.Cool, "酷冷模式" },
        { PerformanceModeOnUI.Quiet, "安静模式" },
        { PerformanceModeOnUI.Extreme, "极限模式" },
        { PerformanceModeOnUI.Balance, "平衡模式" },
        { PerformanceModeOnUI.Eco, "Eco（节能模式）" },
        { PerformanceModeOnUI.Unleash, "大师模式" }
    };

    public static readonly Dictionary<PerformanceModeOnUI, string> ModeDescriptions =
    new Dictionary<PerformanceModeOnUI, string>
    {
        { PerformanceModeOnUI.Default, "适合各种类型的任务。" },
        { PerformanceModeOnUI.Performance, "适合游戏和内容创作。可能提高温度和噪音水平。\n注意，在此模式下，OSH会将Ppab条件锁定为设定值以避免系统降低性能。" },
        { PerformanceModeOnUI.Cool, "适合轻度任务。降低 CPU 和 GPU 温度。" },
        { PerformanceModeOnUI.Quiet, "通过降低性能将风扇噪音保持在最低限度。" },
        { PerformanceModeOnUI.Extreme, "解除功率限制以获得最高性能。即使在连接电源时，系统也可能从电池中获取额外电力。建议高级用户使用。\n注意，在此模式下，OSH会将Ppab条件锁定为设定值以避免系统降低性能。" },
        { PerformanceModeOnUI.Balance, "适合常规任务。降低性能上限换取更低的噪音和温度，但可能同时改变其它选项的实际生效值。" },
        { PerformanceModeOnUI.Eco, "限制系统性能和功耗，以降低热量和噪音水平。当切换到节能模式时，屏幕可能会短暂闪烁。" },
        { PerformanceModeOnUI.Unleash, "解除功率限制以获得最高性能。即使在连接电源时，系统也可能从电池中获取额外电力。建议高级用户使用。\n注意，在此模式下，OSH会将Ppab条件锁定为设定值以避免系统降低性能。" }
    };

    public enum PerformanceMode {
      Default = 0,
      Performance = 1,
      Cool = 2,
      Quiet = 3,
      Extreme = 4,
      L8 = 4,
      L0 = 16, // 0x00000010
      L5 = 17, // 0x00000011
      L1 = 32, // 0x00000020
      L6 = 33, // 0x00000021
      L2 = 48, // 0x00000030
      L7 = 49, // 0x00000031
      L3 = 64, // 0x00000040
      L4 = 80, // 0x00000050
      Eco = 256, // 0x00000100
    }

    public static bool IsPowerControlSupported(DeviceEnums.DeviceType deviceType) {
      if (DeviceModel.DeviceType == DeviceEnums.DeviceType.HPPC)
        return false;
      else if (!DeviceModel.IsDesktop && !PerformanceControlHelper.IsPavilionGaming) {
        return IsSupported() && deviceType != DeviceEnums.DeviceType.Gamora10;
      } else
        return IsSwFanControlSupport();
    }

    private static bool? _isPerformanceModeSupported;
    private static bool? _isSupported;
    public static bool IsSupported() {
      if (!_isSupported.HasValue) {
        _isSupported = new bool?(false);
        foreach (PerformanceCtrlPlatform supportPlatform in PerformanceControlHelper.SupportPlatforms) {
          if (string.Equals(supportPlatform.SSID, DeviceModel.ThisSystemID)) {
            _isPerformanceModeSupported = new bool?(supportPlatform.AlwaysSupport);
            _isSupported = !_isPerformanceModeSupported.Value ? new bool?(PerformanceControlHelper.IsBiosCoolModeSupported) : new bool?(true);
            break;
          }
        }
        if (!_isSupported.Value && (!_isPerformanceModeSupported.HasValue || !_isPerformanceModeSupported.Value))
          _isSupported = _isPerformanceModeSupported = GetThermalPolicyVersion() == ThermalPolicyVersion.V1;
      }
      return _isSupported.Value;
    }

    public static bool IsSwFanControlSupport() {
      byte[] systemDesignData = GetSystemDesignData();
      if (systemDesignData != null && systemDesignData.Length != 0) {
        return (systemDesignData[4] & 1) > 0;
      }
      return false;
    }

    public static ThermalPolicyVersion GetThermalPolicyVersion() {
      ThermalPolicyVersion thermalPolicyVersion = ThermalPolicyVersion.V0;
      byte[] systemDesignData = GetSystemDesignData();
      if (systemDesignData != null && systemDesignData.Length != 0)
        thermalPolicyVersion = (ThermalPolicyVersion)systemDesignData[3];
      if ((new string[6]
      {
        "8607",
        "8746",
        "8747",
        "8749",
        "874A",
        "8748"
      }).Contains(OmenSMBiosHelper.SystemID))
        thermalPolicyVersion = ThermalPolicyVersion.V0;
      return thermalPolicyVersion;
    }

    /// <summary>
    /// 获取当前机型支持的性能模式列表（UI 层）
    /// </summary>
    public static List<PerformanceModeOnUI> GetSupportedPerformanceModes() {
      var modes = new List<PerformanceModeOnUI>();
      byte[] design = GetSystemDesignData();
      if (design == null || design.Length < 5) return modes; // 无数据

      ThermalPolicyVersion version = GetThermalPolicyVersion();

      // 从 design[4] 提取能力位
      bool swFanControl = (design[4] & 0x01) != 0;   // bit0
      bool turboSupport = (design[4] & 0x02) != 0;   // bit1 (Extreme / Unleash 相关)

      if (version == ThermalPolicyVersion.V1) {
        modes.Add(PerformanceModeOnUI.Eco);
        modes.Add(PerformanceModeOnUI.Balance);
        if (swFanControl) {
          modes.Add(PerformanceModeOnUI.Performance);
          if (turboSupport)
            modes.Add(PerformanceModeOnUI.Unleash);
        }
      } else {
        modes.Add(PerformanceModeOnUI.Eco);
        modes.Add(PerformanceModeOnUI.Default);
        modes.Add(PerformanceModeOnUI.Cool);
        if (turboSupport)
          modes.Add(PerformanceModeOnUI.Performance);
        
      }
      return modes;
    }

    /// <summary>
    /// 根据 UI 层性能模式和当前热策略版本，自动映射为 EC 风扇指令，
    /// </summary>
    public static void SetFanMode(PerformanceModeOnUI uiMode) {
      ThermalPolicyVersion version = GetThermalPolicyVersion();
      byte ecCommand = 0;

      switch (version) {
        case ThermalPolicyVersion.V0:
          // V0：Eco → Default(0)，其他模式保持原值（底层枚举值）
          ecCommand = (byte)(uiMode == PerformanceModeOnUI.Eco
                             ? PerformanceModeOnUI.Default
                             : uiMode);
          break;

        case ThermalPolicyVersion.V1:
          switch (uiMode) {
            case PerformanceModeOnUI.Default:
            case PerformanceModeOnUI.Balance:
            case PerformanceModeOnUI.Eco:
              ecCommand = (byte)PerformanceMode.L2;   // 48
              break;
            case PerformanceModeOnUI.Performance:
              ecCommand = (byte)PerformanceMode.L7;   // 49
              break;
            case PerformanceModeOnUI.Cool:
              ecCommand = (byte)PerformanceMode.L4;   // 80
              break;
            case PerformanceModeOnUI.Extreme:
            case PerformanceModeOnUI.Unleash:
              ecCommand = (byte)PerformanceMode.L7;
              break;
            case PerformanceModeOnUI.Quiet:
            default:
              ecCommand = (byte)PerformanceMode.L2;   // 回退为平衡
              break;
          }
          break;
      }

      SendOmenBiosWmi(0x1A, new byte[] { 0xFF, ecCommand }, 0);
    }

    public static byte[] SetFanMode(PerformanceMode mode) {
      return SendOmenBiosWmi(0x1A, new byte[] { 0xFF, (byte)mode }, 0);
    }

    public static void SetUnleashMode() {
      SetFanMode(PerformanceMode.L7);
    }

    public static void SetBalanceMode() {
      SetFanMode(PerformanceMode.L2);
    }

    /// <summary>
    /// 设置 GPU 实时功耗状态（对应 commandType=34）
    /// </summary>
    /// <param name="enableTgp">是否启用可配置 TGP</param>
    /// <param name="enablePpab">是否启用 PPAB</param>
    /// <param name="dState">功耗状态（1=正常, 2=低功耗）</param>
    /// <param name="gps">图形性能级别（取决于平台配置的 GpsMin/MaxTemperature）</param>
    public static void SetGpuPowerState(bool enableTgp, bool enablePpab, int dState = 1, int gps = 0) {
      byte[] data = new byte[4]
      {
        Convert.ToByte(enableTgp),
        Convert.ToByte(enablePpab),
        Convert.ToByte(dState),
        Convert.ToByte(gps)
      };
      SendOmenBiosWmi(0x22, data, 0, 0x20008); // commandType=34, command=131080
    }

    // Tpp设置
    public static void SetConcurrentTdp(byte value) {
      SendOmenBiosWmi(0x29, new byte[] { 0xFF, 0xFF, 0xFF, value }, 0);
    }

    // PL2和PL1，立即生效，狂暴平衡都生效，直接对应功率W，1-254，需关闭ts，再点击狂暴模式失效
    public static void SetCpuPowerLimit(byte value) {
      SendOmenBiosWmi(0x29, new byte[] { value, value, 0xFF, 0xFF }, 0);
      //Console.WriteLine("SetCpuPowerLimit: " + value);
    }

    // PL4，狂暴平衡都生效，50-19，100-54，180-106，200-122，需关闭ts，1-254，和SetCpuPowerLimit优先级相同
    public static void SetCpuPowerLimit4(byte value) {
      SendOmenBiosWmi(0x29, new byte[] { 0xFF, 0xFF, value, 0xFF }, 0);
    }

    public static bool IsTwoBytePL4Supported() {
      byte[] data = GetSystemDesignData();
      if (data == null || data.Length < 5) {
        Logger.Error("[ERROR] 无法获取 SystemDesignData");
        return false;
      }

      // data[4] 的 Bit4 (掩码 0x10) 就是 TwoBytePL4Support 标志
      return (data[4] & 0x10) != 0;
    }

    public static void SetPL4DoubleByte(ushort pl4Value) {
      byte[] data = new byte[128];
      data[0] = 0x20;                         // 固定标识
      data[2] = (byte)(pl4Value & 0xFF);       // PL4 低字节
      data[3] = (byte)((pl4Value >> 8) & 0xFF);// PL4 高字节
                                               // 其余保留位用默认值
      data[6] = 0xFF; data[7] = 0xFF;
      data[10] = 0xFF; data[11] = 0xFF;

      SendOmenBiosWmi(0x37, data, 0); // commandType = 55 = 0x37
    }

    public static void SetMaxFanSpeedOn() {
      SendOmenBiosWmi(0x27, new byte[] { 0x01 }, 0);
    }

    public static void SetMaxFanSpeedOff() {
      SendOmenBiosWmi(0x27, new byte[] { 0x00 }, 0);
    }

    public static void BacklightOn() {
      SendOmenBiosWmi(0x05, new byte[] { 0xE4 }, 0, 0x20009);
    }

    public static void BacklightOff() {
      SendOmenBiosWmi(0x05, new byte[] { 0x64 }, 0, 0x20009);
    }

    public static byte[] GetLightColor() {
      // commandType = 2，无额外输入，读取128字节，前3字节为RGB
      return SendOmenBiosWmi(0x02, new byte[1] { 0 }, 128, 0x20009);
    }

    /// <summary>
    /// 设置灯效颜色（inputData 通常为 3 字节 RGB 或 4 字节包含亮度）
    /// </summary>
    /// <returns>true 表示命令执行成功，false 表示失败</returns>
    public static bool SetLightColor(byte[] inputData) {
      // commandType = 3，写操作，期望返回4字节（实际不关心数据，只判断成功与否）
      byte[] result = SendOmenBiosWmi(0x03, inputData, 4, 0x20009);
      return result != null; // 成功时返回非空字节数组（哪怕全0），失败返回null
    }

    /// <summary>
    /// 设置亮度（0～100）
    /// </summary>
    /// <returns>true 表示成功，false 表示失败</returns>
    public static bool SetBrightness(byte value) {
      byte[] inputData = new byte[128];
      inputData[0] = value;
      byte[] result = SendOmenBiosWmi(0x05, inputData, 4, 0x20009);
      return result != null;
    }

    /// <summary>
    /// 获取当前 LED 动画效果编号
    /// </summary>
    public static int? GetLedAnimation() {
      byte[] result = SendOmenBiosWmi(0x06, new byte[1] { 0 }, 128, 0x20009);
      if (result != null && result.Length > 0)
        return result[0];
      return null;
    }

    /// <summary>
    /// 设置 LED 动画效果（inputData 格式取决于 EC 期望，通常为效果编号+参数）
    /// </summary>
    /// <returns>true 表示成功，false 表示失败</returns>
    public static bool SetLedAnimation(byte[] inputData) {
      byte[] result = SendOmenBiosWmi(0x07, inputData, 4, 0x20009);
      return result != null;
    }

    //// 似乎没有作用，且不支持AMD
    //public static void InitializeIntelOC() {
    //  string outputData = SendOmenBiosWmi(0x35, new byte[] { 0x00, 0x00, 0x00, 0x00 }, 128);
    //  //Console.WriteLine("+ OK: " + outputData);
    //}

    //// 可导致直接黑屏
    //public static void SetVoltageOffset(int volOff) {
    //  byte[] dataIn = new byte[128];
    //  dataIn[0] = 0x00;
    //  dataIn[1] = 0x03;
    //  dataIn[2] = (byte)(volOff < 0 ? 0 : 1);
    //  dataIn[3] = (byte)(Math.Abs(volOff) / 256);
    //  dataIn[4] = (byte)(Math.Abs(volOff) % 256);
    //  string outputData = SendOmenBiosWmi(0x37, dataIn, 4);
    //  Console.WriteLine("+ OK: " + outputData);
    //}

    public static byte[] SendOmenBiosWmi(uint commandType, byte[] data, int outputSize, uint command = 0x20008) {
      uint returnCode;
      string error;
      return SendOmenBiosWmiEx(commandType, data, outputSize, command, out returnCode, out error);
    }

    /// <summary>
    /// 与 SendOmenBiosWmi 相同，但额外返回 BIOS 的 rwReturnCode 和失败原因。
    /// 降电压需要区分“命令被 BIOS 拒绝”和“WMI 本身不可用”。
    /// </summary>
    public static byte[] SendOmenBiosWmiEx(uint commandType, byte[] data, int outputSize, uint command,
                                           out uint returnCode, out string error) {
      const string namespaceName = @"root\wmi";
      const string className = "hpqBIntM";
      string methodName = "hpqBIOSInt" + outputSize.ToString();
      byte[] sign = { 0x53, 0x45, 0x43, 0x55 };
      returnCode = uint.MaxValue;
      error = null;

      try {
        // ① ManagementClass 本身也必须 Dispose
        using (var biosDataInClass = new ManagementClass(namespaceName, "hpqBDataIn", null))
        using (var biosDataIn = biosDataInClass.CreateInstance()) {
          biosDataIn["Command"] = command;
          biosDataIn["CommandType"] = commandType;
          biosDataIn["Sign"] = sign;
          if (data != null) {
            biosDataIn["hpqBData"] = data;
            biosDataIn["Size"] = (uint)data.Length;
          } else {
            biosDataIn["Size"] = (uint)0;
          }

          // ② searcher、collection、biosMethods 全部局部化并 Dispose
          using (var localSearcher = new ManagementObjectSearcher(namespaceName, $"SELECT * FROM {className}"))
          using (var collection = localSearcher.Get()) {
            ManagementObject biosMethods = collection.Cast<ManagementObject>().FirstOrDefault();
            if (biosMethods == null) {
              error = "hpqBIntM WMI class not found";
              return null;
            }

            using (biosMethods)
            using (var inParams = biosMethods.GetMethodParameters(methodName)) {
              inParams["InData"] = biosDataIn;

              using (var result = biosMethods.InvokeMethod(methodName, inParams, null)) {
                using (var outData = result["OutData"] as ManagementBaseObject) {
                  if (outData == null) {
                    error = "BIOS WMI returned no OutData";
                    Logger.Error(": SendOmenBiosWmi: " + $"(CommandType=0x{commandType:X2})" + " - " + error);
                    return null;
                  }

                  returnCode = (uint)outData["rwReturnCode"];
                  if (returnCode == 0) {
                    if (outputSize != 0) {
                      byte[] output = outData["Data"] as byte[];
                      if (output == null) {
                        error = "BIOS WMI returned no Data";
                        return null;
                      }
                      return output;
                    } else {
                      return Array.Empty<byte>();
                    }
                  } else {
                    string errorMessage = "";
                    switch (returnCode) {
                      case 0x03: errorMessage = " - Command Not Available"; break;
                      case 0x05: errorMessage = " - Input or Output Size Too Small"; break;
                    }
                    error = $"BIOS rwReturnCode=0x{returnCode:X2}{errorMessage}";
                    Logger.Error(": SendOmenBiosWmi: " + $"(CommandType=0x{commandType:X2})" + " - Failed: Error " + errorMessage);
                  }
                }
              }
            }
          }
        }
      } catch (ManagementException ex) {
        error = $"- WMI Exception (CommandType=0x{commandType:X2}): {ex.ErrorCode} - {ex.Message}";
        Logger.Error(": SendOmenBiosWmi:- Failed: Error " + error);
      } catch (Exception ex) {
        error = $"- Unexpected Exception (CommandType=0x{commandType:X2}): {ex.Message}";
        Logger.Error(": SendOmenBiosWmi:- Failed: Error " + error);
      }
      return null;
    }

    public static void OmenKeyOff() {
      const string namespaceName = @"root\subscription";
      var scope = new ManagementScope(namespaceName);

      try {
        scope.Connect();

        var query = new ObjectQuery("SELECT * FROM __EventFilter WHERE Name='OmenKeyFilter'");
        var searcher = new ManagementObjectSearcher(scope, query);
        foreach (ManagementObject mo in searcher.Get()) {
          mo.Delete();
        }

        query = new ObjectQuery("SELECT * FROM CommandLineEventConsumer WHERE Name='OmenKeyConsumer'");
        searcher = new ManagementObjectSearcher(scope, query);
        foreach (ManagementObject mo in searcher.Get()) {
          mo.Delete();
        }

        query = new ObjectQuery("SELECT * FROM __FilterToConsumerBinding WHERE Filter='__EventFilter.Name=\"OmenKeyFilter\"'");
        searcher = new ManagementObjectSearcher(scope, query);
        foreach (ManagementObject mo in searcher.Get()) {
          mo.Delete();
        }

        //Console.WriteLine("Omen Key Off completed successfully.");
      } catch (Exception ex) {
        Logger.Error("Error: " + ex.Message);
      }
    }

    public static void OmenKeyOn(string method) {
      const string namespaceName = @"root\subscription";
      var scope = new ManagementScope(namespaceName);

      try {
        scope.Connect();

        // Create CommandLineEventConsumer
        var consumerClass = new ManagementClass(scope, new ManagementPath("CommandLineEventConsumer"), null);
        var consumer = consumerClass.CreateInstance();
        string currentPath = AppDomain.CurrentDomain.BaseDirectory;
        if (OmenKeyActions.UsesPipe(method)) {
          consumer["CommandLineTemplate"] = @"cmd /c echo OmenKeyTriggered > \\.\pipe\OmenSuperHubPipe";
        } else {
          consumer["CommandLineTemplate"] = @"C:\Windows\System32\schtasks.exe /run /tn ""Omen Key""";
        }
        consumer["Name"] = "OmenKeyConsumer";
        consumer.Put();

        // Create EventFilter
        var filterClass = new ManagementClass(scope, new ManagementPath("__EventFilter"), null);
        var filter = filterClass.CreateInstance();
        filter["EventNameSpace"] = @"root\wmi";
        filter["Name"] = "OmenKeyFilter";
        filter["Query"] = "SELECT * FROM hpqBEvnt WHERE eventData = 8613 AND eventId = 29";
        filter["QueryLanguage"] = "WQL";
        filter.Put();

        // Create FilterToConsumerBinding
        var bindingClass = new ManagementClass(scope, new ManagementPath("__FilterToConsumerBinding"), null);
        var binding = bindingClass.CreateInstance();
        binding["Consumer"] = new ManagementPath(@"root\subscription:CommandLineEventConsumer.Name='OmenKeyConsumer'");
        binding["Filter"] = new ManagementPath(@"root\subscription:__EventFilter.Name='OmenKeyFilter'");
        binding.Put();

        //Console.WriteLine("Omen Key On completed successfully.");
      } catch (Exception ex) {
        Logger.Error("Error: " + ex.Message);
      }
    }
  }
}
