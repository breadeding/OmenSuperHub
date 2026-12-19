using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Hp.Bridge.Client.SDKs.PerformanceControl.DataStructure;
using HP.Omen.Core.Common.NVidiaApi;
using HP.Omen.Core.Common.PowerControl.Enum;
using HP.Omen.Core.Model.Device.Models;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;
using OmenSuperHub.CpuVoltage;
using static OmenSuperHub.GpuAppManager;
using static OmenSuperHub.OmenHardware;

namespace OmenSuperHub {
  static partial class Program {
    private static List<int> frameRateMap = new List<int>();

    private static void InitFrameRateMap() {
      frameRateMap.Clear();

      frameRateMap.Add(0); // index 0 = 0

      for (int v = 1; v <= 5; v += 1)
        frameRateMap.Add(v);

      for (int v = 5; v <= 60; v += 5)
        frameRateMap.Add(v);

      for (int v = 60; v <= 240; v += 10)
        frameRateMap.Add(v);

      for (int v = 240; v <= 1000; v += 20)
        frameRateMap.Add(v);
    }

    private static int IndexToFrameRate(int index) {
      if (index < 0) return 0;
      if (index >= frameRateMap.Count) return frameRateMap[frameRateMap.Count - 1];
      return frameRateMap[index];
    }

    private static int FrameRateToIndex(int value) {
      int bestIndex = 0;
      int bestDiff = int.MaxValue;

      for (int i = 0; i < frameRateMap.Count; i++) {
        int diff = Math.Abs(frameRateMap[i] - value);
        if (diff < bestDiff) {
          bestDiff = diff;
          bestIndex = i;
        }
      }

      return bestIndex;
    }

    /// <summary>
    /// 获取当前系统 UI 语言对应的语言代码（zh-CN / zh-TW / en）
    /// 若无法匹配，返回 "en"
    /// </summary>
    private static string GetSystemLanguage() {
      string cultureName = CultureInfo.CurrentUICulture.Name;

      // 简体中文：zh-CN, zh-Hans, zh-SG 等
      if (cultureName.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
          cultureName.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
          cultureName.Equals("zh-SG", StringComparison.OrdinalIgnoreCase)) {
        return "zh-CN";
      }
      // 繁体中文：zh-TW, zh-HK, zh-MO, zh-Hant 等
      if (cultureName.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
          cultureName.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
          cultureName.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) ||
          cultureName.Equals("zh-MO", StringComparison.OrdinalIgnoreCase)) {
        return "zh-TW";
      }
      // 英语：en, en-US, en-GB 等
      if (cultureName.StartsWith("en", StringComparison.OrdinalIgnoreCase)) {
        return "en";
      }
      // 其他语言默认英语
      return "en";
    }

    /// <summary>
    /// 从注册表加载设备信息缓存（deviceDisplayName / cycleNumber / deviceType / supportDojo）及 alreadyRead。
    /// 若注册表中无对应设备信息项，则从 DeviceModel 获取后写入注册表供后续启动使用。
    /// </summary>
    static void LoadDeviceInfoFromRegistry() {
      // ── 设备信息（缓存命中则直接用，否则从 DeviceModel 获取）────────────────
      bool needFetch = false;
      // ── alreadyRead（无论设备信息是否缓存都要读）────────────────────────────
      try {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
          if (key != null) {
            alreadyRead = (int)key.GetValue("AlreadyRead", 0);
            string cachedName = key.GetValue("DeviceDisplayName") as string;
            object cachedCycle = key.GetValue("CycleNumber");
            string cachedType = key.GetValue("DeviceType") as string;
            object cachedDojo = key.GetValue("SupportDojo");
            string cachedSSID = key.GetValue("SystemSSID") as string;
            string cachedSku = key.GetValue("Sku") as string;

            if (!string.IsNullOrEmpty(cachedName)
              && cachedCycle != null
              && !string.IsNullOrEmpty(cachedType)
              && cachedDojo != null
              && !string.IsNullOrEmpty(cachedSSID)
              && !string.IsNullOrEmpty(cachedSku)) {
              deviceDisplayName = cachedName;
              cycleNumber = (int)cachedCycle;
              supportDojo = ((int)cachedDojo) != 0;
              systemSSID = cachedSSID;
              sku = cachedSku;
              if (Enum.TryParse<DeviceEnums.DeviceType>(cachedType, out var parsedType))
                deviceType = parsedType;
              else {
                needFetch = true;
                Logger.Error($"LoadDeviceInfoFromRegistry: 无法解析 DeviceType={cachedType}，将重新从 DeviceModel 获取");
              }
            } else {
              needFetch = true;
            }
          } else {
            needFetch = true; // 全新安装，注册表键不存在
          }
        }
      } catch (Exception ex) {
        needFetch = true;
        Logger.Error($"LoadDeviceInfoFromRegistry: 读取设备信息失败: {ex.Message}");
      }

      if (needFetch)
        FetchAndCacheDeviceInfo();
      else
        System.Threading.Tasks.Task.Delay(2000).ContinueWith(_ => FetchAndCacheDeviceInfo());
    }

    private sealed class PlatformSkuEntry {
      public string SSID { get; set; }
      public string Sku { get; set; }
      public string DefaultSkuCpuPart { get; set; }
      public string DefaultSkuGpuPart { get; set; }
      public string DefaultSkuAdapterPart { get; set; }
      public object GetSkuCpuPart { get; set; }
      public object GetSkuGpuPart { get; set; }
      public object GetSkuAdapterPart { get; set; }
      public bool DistinguishIrAndBoard { get; set; }

      public bool HasDynamicSku {
        get {
          return !string.IsNullOrEmpty(DefaultSkuCpuPart) ||
            !string.IsNullOrEmpty(DefaultSkuGpuPart) ||
            !string.IsNullOrEmpty(DefaultSkuAdapterPart) ||
            GetSkuCpuPart != null || GetSkuGpuPart != null || GetSkuAdapterPart != null ||
            DistinguishIrAndBoard;
        }
      }
    }

    private static readonly object platformSkuEntriesLock = new object();
    private static List<PlatformSkuEntry> platformSkuEntries;

    static string ReadEmbeddedResourceText(Assembly assembly, string resourceName) {
      using (var stream = assembly.GetManifestResourceStream(resourceName)) {
        if (stream == null)
          throw new FileNotFoundException($"找不到嵌入资源 {resourceName}", resourceName);
        using (var reader = new StreamReader(stream))
          return reader.ReadToEnd();
      }
    }

    // 与官方 GetPlatformSettings 读取同一份配置，但避免为简单 JSON 初始化整套 Helper 和 JSON.NET。
    static PlatformSettings LoadPlatformSettings(string platform, string platformSku) {
      try {
        string resourceName = "HP.Omen.Core.Common.PowerControl.JSON." + platform +
          (string.IsNullOrEmpty(platformSku) ? "" : "_" + platformSku) + ".json";
        Assembly commonAssembly = AppDomain.CurrentDomain.GetAssemblies()
          .FirstOrDefault(x => x.GetName().Name == "HP.Omen.Core.Common") ??
          Assembly.Load("HP.Omen.Core.Common");
        string json = ReadEmbeddedResourceText(commonAssembly, resourceName);
        return new JavaScriptSerializer().Deserialize<PlatformSettings>(json);
      } catch (Exception ex) {
        Logger.Error($"平台设置轻量加载失败，回退官方实现: {ex.Message}");
        return PerformanceControlHelper.GetPlatformSettings(platform, platformSku);
      }
    }

    // 官方列表含有字符串外的 // 注释；JavaScriptSerializer 不支持注释，需先安全移除。
    static string StripJsonComments(string json) {
      var result = new StringBuilder(json.Length);
      bool inString = false;
      bool escaped = false;
      for (int i = 0; i < json.Length; i++) {
        char c = json[i];
        if (inString) {
          result.Append(c);
          if (escaped) escaped = false;
          else if (c == '\\') escaped = true;
          else if (c == '"') inString = false;
          continue;
        }
        if (c == '"') {
          inString = true;
          result.Append(c);
        } else if (c == '/' && i + 1 < json.Length && json[i + 1] == '/') {
          i += 2;
          while (i < json.Length && json[i] != '\r' && json[i] != '\n') i++;
          i--;
        } else if (c == '/' && i + 1 < json.Length && json[i + 1] == '*') {
          i += 2;
          while (i + 1 < json.Length && (json[i] != '*' || json[i + 1] != '/')) {
            if (json[i] == '\r' || json[i] == '\n') result.Append(json[i]);
            i++;
          }
          i++;
        } else {
          result.Append(c);
        }
      }
      return result.ToString();
    }

    static bool TryGetFixedPlatformSku(string ssid, out string fixedSku) {
      fixedSku = null;
      lock (platformSkuEntriesLock) {
        if (platformSkuEntries == null) {
          string json = ReadEmbeddedResourceText(typeof(DeviceModel).Assembly,
            "HP.Omen.Core.Model.Device.JSON.PerformancePlatformList.json");
          platformSkuEntries = new JavaScriptSerializer()
            .Deserialize<List<PlatformSkuEntry>>(StripJsonComments(json));
        }
        var entry = platformSkuEntries.FirstOrDefault(x =>
          string.Equals(x.SSID, ssid, StringComparison.Ordinal));
        if (entry == null || entry.HasDynamicSku)
          return false;
        fixedSku = entry.Sku;
        return true;
      }
    }

    static string GetPlatformSkuWithFallback(string ssid) {
      try {
        string fixedSku;
        if (TryGetFixedPlatformSku(ssid, out fixedSku)) {
          // 保持官方 GetPlatformSku 的缓存副作用，供后续性能控制功能使用。
          PerformanceControlGlobalSettings.LastLoadedJsonSku = fixedSku;
          PerformanceControlGlobalSettings.LoadedJsonSku = fixedSku;
          return fixedSku;
        }
      } catch (Exception ex) {
        Logger.Error($"固定 SKU 轻量查询失败，回退官方实现: {ex.Message}");
      }
      // 部分机型需按 CPU、GPU、适配器、电源状态等动态生成 SKU，继续使用官方逻辑。
      return PerformanceControlHelper.GetPlatformSku(isInit: true);
    }

    /// <summary>
    /// 从 DeviceModel 获取设备信息并写入注册表缓存。
    /// </summary>
    static void FetchAndCacheDeviceInfo() {
      try {
        deviceDisplayName = DeviceModel.OmenPlatform.DisplayName;
        cycleNumber = DeviceModel.GetCycleNumber(DeviceModel.OmenPlatform.ProductNum.FirstOrDefault((SSIDInfo x) => x.SSID.Equals(DeviceModel.ThisSystemID)).Cycle);
        deviceType = DeviceModel.OmenPlatform.Name;
        supportDojo = DeviceModel.OmenPlatform.Feature.Contains("DojoLighting");
        systemSSID = DeviceModel.ThisSystemID;
        sku = GetPlatformSkuWithFallback(systemSSID);
        SaveDeviceInfoToRegistry();
      } catch (Exception ex) {
        Logger.Error($"FetchAndCacheDeviceInfo 失败: {ex.Message}");
      }
    }

    /// <summary>
    /// 将设备信息写入注册表缓存。
    /// </summary>
    static void SaveDeviceInfoToRegistry() {
      try {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub", writable: true)) {
          if (key == null) {
            Logger.Info($"全新安装，暂不保存键值。");
            return;
          }
          key.SetValue("DeviceDisplayName", deviceDisplayName, RegistryValueKind.String);
          key.SetValue("CycleNumber", cycleNumber, RegistryValueKind.DWord);
          key.SetValue("DeviceType", deviceType.ToString(), RegistryValueKind.String);
          key.SetValue("SupportDojo", supportDojo ? 1 : 0, RegistryValueKind.DWord);
          key.SetValue("SystemSSID", systemSSID, RegistryValueKind.String);
          key.SetValue("Sku", sku, RegistryValueKind.String);
        }
      } catch (Exception ex) {
        Logger.Error($"SaveDeviceInfoToRegistry 失败: {ex.Message}");
      }
    }

    static void LoadLanguageSetting() {
      try {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
          if (key != null) {
            // 注册表中有保存的语言 → 使用保存的值
            string savedLang = (string)key.GetValue("AppLanguage", null);
            if (!string.IsNullOrEmpty(savedLang)) {
              appLanguage = savedLang;
            } else {
              // 首次运行，无注册表值 → 使用系统语言
              appLanguage = GetSystemLanguage();
              // 可选：立即将系统语言写入注册表，避免下次启动再检测
              SaveConfig("AppLanguage");
            }
          } else {
            // 注册表键不存在（全新安装）→ 使用系统语言
            appLanguage = GetSystemLanguage();
          }
        }
      } catch { }
      ApplyLanguage(appLanguage);
    }

    static void LoadColorModeSetting() {
      colorMode = AppTheme.SystemMode;
      try {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
          if (key != null)
            colorMode = AppTheme.NormalizeMode(key.GetValue("ColorMode", AppTheme.SystemMode) as string);
        }
      } catch (Exception ex) {
        Logger.Error($"LoadColorModeSetting: {ex.Message}");
      }
    }

    static void ApplyLanguage(string lang) {
      switch (lang) {
        case "zh-TW": Strings.Current = AppLanguage.TraditionalChinese; break;
        case "en": Strings.Current = AppLanguage.English; break;
        default: Strings.Current = AppLanguage.SimplifiedChinese; break;
      }
    }

    // 任务已存在且关键定义未变化时直接复用，避免每次启动都向 Task Scheduler 重写。
    static bool IsAutoStartTaskCurrent(TaskService ts, string taskName, string exePath,
        string arguments, TaskTriggerType triggerType, bool hidden, bool ignoreNewInstances) {
      var existingTask = ts.FindTask(taskName);
      if (existingTask == null)
        return false;

      TaskDefinition actual = existingTask.Definition;
      if (!actual.Settings.Enabled || actual.Actions.Count != 1 || actual.Triggers.Count != 1)
        return false;
      if (!(actual.Actions[0] is ExecAction action) || actual.Triggers[0].TriggerType != triggerType)
        return false;

      string actualPath = (action.Path ?? "").Trim().Trim('"');
      string expectedPath = (exePath ?? "").Trim().Trim('"');
      if (!string.Equals(actualPath, expectedPath, StringComparison.OrdinalIgnoreCase) ||
          !string.Equals((action.Arguments ?? "").Trim(), (arguments ?? "").Trim(), StringComparison.Ordinal))
        return false;

      if (actual.Principal.RunLevel != TaskRunLevel.Highest ||
          actual.Settings.Hidden != hidden ||
          actual.Settings.DisallowStartIfOnBatteries ||
          actual.Settings.StopIfGoingOnBatteries ||
          actual.Settings.AllowHardTerminate ||
          actual.Settings.ExecutionTimeLimit != TimeSpan.Zero)
        return false;

      return !ignoreNewInstances || actual.Settings.MultipleInstances == TaskInstancesPolicy.IgnoreNew;
    }

    // 任务计划程序
    static void AutoStartEnable() {
      string currentPath = AppDomain.CurrentDomain.BaseDirectory;
      string exePath = Path.Combine(currentPath, "OmenSuperHub.exe");

      using (TaskService ts = new TaskService()) {
        if (IsAutoStartTaskCurrent(ts, "OmenSuperHub", exePath, null, TaskTriggerType.Boot, false, false) &&
            IsAutoStartTaskCurrent(ts, "OmenSuperHub_Logon", exePath, "--relaunch", TaskTriggerType.Logon, true, true))
          return;

        // ── 任务一：系统启动时以 SYSTEM 账户启动 ──────────────────────────
        TaskDefinition tdBoot = ts.NewTask();
        tdBoot.RegistrationInfo.Description = "Start OmenSuperHub at system boot";
        tdBoot.Principal.RunLevel = TaskRunLevel.Highest;
        tdBoot.Principal.UserId = "SYSTEM";
        tdBoot.Principal.LogonType = TaskLogonType.ServiceAccount;

        tdBoot.Actions.Add(new ExecAction(exePath, null, null));

        BootTrigger bootTrigger = new BootTrigger();
        // bootTrigger.Delay = TimeSpan.FromSeconds(10); // 可选：延迟启动
        tdBoot.Triggers.Add(bootTrigger);

        tdBoot.Settings.DisallowStartIfOnBatteries = false;
        tdBoot.Settings.StopIfGoingOnBatteries = false;
        tdBoot.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        tdBoot.Settings.AllowHardTerminate = false;

        ts.RootFolder.RegisterTaskDefinition(@"OmenSuperHub", tdBoot);
        //Console.WriteLine("任务一已创建：系统启动时运行。");

        // ── 任务二：用户登录时重启────────────────────────
        TaskDefinition tdLogon = ts.NewTask();
        tdLogon.RegistrationInfo.Description = "Restart OmenSuperHub at user logon";
        tdLogon.Principal.RunLevel = TaskRunLevel.Highest;

        tdLogon.Actions.Add(new ExecAction(
          exePath,
          "--relaunch",  // 传入参数，触发静默重启逻辑
          null
        ));

        LogonTrigger logonTrigger = new LogonTrigger();
        try {
          string currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
          if (!string.IsNullOrWhiteSpace(currentUser))
            logonTrigger.UserId = currentUser;
        } catch { }
        tdLogon.Triggers.Add(logonTrigger);

        tdLogon.Settings.Hidden = true; // 任务本身也隐藏
        tdLogon.Settings.DisallowStartIfOnBatteries = false;
        tdLogon.Settings.StopIfGoingOnBatteries = false;
        tdLogon.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        tdLogon.Settings.AllowHardTerminate = false;
        tdLogon.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;

        ts.RootFolder.RegisterTaskDefinition(@"OmenSuperHub_Logon", tdLogon);
        //Console.WriteLine("任务二已创建：用户登录时重启。");
      }
    }

    static void AutoStartDisable() {
      using (TaskService ts = new TaskService()) {
        string[] taskNames = { "OmenSuperHub", "OmenSuperHub_Logon" };

        foreach (string taskName in taskNames) {
          Task existingTask = ts.FindTask(taskName);
          if (existingTask != null) {
            ts.RootFolder.DeleteTask(taskName);
            //Console.WriteLine($"任务 {taskName} 已删除。");
          } else {
            //Console.WriteLine($"任务 {taskName} 不存在，无需删除。");
          }
        }
      }
    }

    static void RestoreCPUPower() {
      // 恢复CPU功耗设定
      if (cpuPower.Contains(" W")) {
        int value = int.Parse(cpuPower.Replace(" W", "").Trim());
        if (isCPUPowerControlSupported && value >= 10 && value <= 254) {
          SetCpuPowerLimit((byte)value);
        }
      }
    }

    static void RestorePowerConfig() {
      SetUnleashMode();
      System.Threading.Tasks.Task.Delay(1000).ContinueWith(_ => {
        RestoreCPUPower();
        SetGpuPowerState(tgpPower == "on", ppabPower == "on", dState == "normal" ? 1 : 2);
        if (tppPower.Contains(" W")) {
          int value = int.Parse(tppPower.Replace(" W", "").Trim());
          if (value >= 20 && value <= 254) {
            SetConcurrentTdp((byte)value);
          }
        }
      });
    }

    static void RestoreFanControl() {
      if (fanControl == "auto") {
        SetMaxFanSpeedOff();
        fanControlTimer.Change(0, 1000);
        UpdateCheckedState("fanControlGroup", Strings.FanAuto);
      } else if (fanControl.Contains("max")) {
        SetMaxFanSpeedOn();
        fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
        UpdateCheckedState("fanControlGroup", Strings.FanMax);
      } else if (fanControl.Contains(" RPM")) {
        SetMaxFanSpeedOff();
        fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
        int rpmValue = int.Parse(fanControl.Replace(" RPM", "").Trim());
        SetFanLevel(rpmValue / 100, rpmValue / 100, Is3FanNb);
        if (fanTrackBar != null) {
          fanTrackBar.Value = rpmValue / 100;
        }
        UpdateCheckedState("fanControlGroup", Strings.SetFanSpeedSlider);
      }
    }

    static void InitMaxTemp() {
      maxCPUTemp = null;
      if (platformSettings != null) {
        int throttle = platformSettings.temperatureThrottlingPerformance;
        if (throttle > 0) {
          maxCPUTemp = throttle;
        }
        if (hasNVIDIAGpu) {
          System.Threading.Tasks.Task.Run(() => {
            throttle = GetGpuTemperatureTarget();
            if (throttle > 50) {
              maxGPUTemp = throttle;
            }
          });
        }
      }
    }

    // 从 platformSettings 提取平台最大转速，独立于风扇配置加载，启动时调用一次
    static void InitPlatformMaxFanSpeed() {
      if (platformSettings == null) return;
      int? maxFanSpeed = null;
      var candidates = new[] {
        platformSettings.SwFanControlCustomDefault,
        platformSettings.SwFanControlCustomPerformance,
        platformSettings.SwFanControlCustomUnleashed
      };
      foreach (var fanCustom in candidates) {
        if (fanCustom?.FanTable == null) continue;
        var cpuSpeeds = fanCustom.FanTable.Fan_Table_CPU_Fan_Speed_List;
        var gpuSpeeds = fanCustom.FanTable.Fan_Table_GPU_Fan_Speed_List;
        if (cpuSpeeds != null)
          foreach (var v in cpuSpeeds)
            if (!maxFanSpeed.HasValue || v > maxFanSpeed.Value) maxFanSpeed = v;
        if (gpuSpeeds != null)
          foreach (var v in gpuSpeeds)
            if (!maxFanSpeed.HasValue || v > maxFanSpeed.Value) maxFanSpeed = v;
      }
      if (maxFanSpeed.HasValue)
        platformMaxFanSpeed = maxFanSpeed.Value * 100;
    }

    static FanCurveProfile CreateDefaultFanCurveProfile(bool isSilent) {
      int? tempDelta = null;
      int maxGPUT = 87;
      if (maxGPUTemp.HasValue) {
        maxGPUT = maxGPUTemp.Value;
      }
      if (maxCPUTemp.HasValue) {
        tempDelta = maxCPUTemp.Value - maxGPUT;
      }

      if (platformMaxFanSpeed.HasValue && maxCPUTemp.HasValue && tempDelta.HasValue) {
        int maxRpm = platformMaxFanSpeed.Value;
        int maxCpu = maxCPUTemp.Value;
        int delta = tempDelta.Value;

        List<int> cpuTempList, cpuSpeedList, gpuTempList, gpuSpeedList;

        if (isSilent) {
          // silent: cpu30/gpu20 → 0RPM, 60℃ → maxRpm/3, 87℃ → maxRpm*2/3, maxTemp → maxRpm
          cpuTempList = new List<int> { 30, 60, 87, maxCpu };
          cpuSpeedList = new List<int> { 0, maxRpm / 3, maxRpm * 2 / 3, maxRpm - maxRpm / 10 };
          gpuTempList = new List<int> { 30 - delta, 60 - delta, 87 - delta, maxGPUT };
          gpuSpeedList = new List<int> { 0, maxRpm / 3, maxRpm * 2 / 3, maxRpm - maxRpm / 10 };
        } else {
          // cool: cpu45/gpu35 → maxRpm/4, (maxTemp-5)℃ → maxRpm
          cpuTempList = new List<int> { 45, maxCpu - 5, maxCpu };
          cpuSpeedList = new List<int> { maxRpm / 4, maxRpm, maxRpm + maxRpm / 10 };
          gpuTempList = new List<int> { 45 - delta, maxGPUT - 5, maxGPUT };
          gpuSpeedList = new List<int> { maxRpm / 4, maxRpm, maxRpm + maxRpm / 10 };
        }

        return new FanCurveProfile(
            NormalizeDefaultFanCurve(cpuTempList, cpuSpeedList, maxCpu),
            NormalizeDefaultFanCurve(gpuTempList, gpuSpeedList, maxGPUT));
      }

      int fallbackCpuMaximum = maxCPUTemp ?? 100;
      int fallbackGpuMaximum = maxGPUTemp ?? 90;
      return new FanCurveProfile(
          NormalizeDefaultFanCurve(
              new List<int> { 50, 60, 85, 100 },
              new List<int> { 1600, 2000, 4000, 5600 },
              fallbackCpuMaximum),
          NormalizeDefaultFanCurve(
              new List<int> { 40, 50, 75, 90 },
              new List<int> { 1600, 2000, 4000, 5600 },
              fallbackGpuMaximum));
    }

    static IEnumerable<FanCurvePoint> NormalizeDefaultFanCurve(
        IList<int> temperatures,
        IList<int> fanSpeeds,
        int temperatureMaximum) {
      var points = temperatures
          .Select((temperature, index) => new FanCurvePoint(
              Math.Max(0, Math.Min(temperatureMaximum, temperature)),
              Math.Max(0, fanSpeeds[index])))
          .GroupBy(point => point.Temperature)
          .Select(group => group.Last())
          .OrderBy(point => point.Temperature)
          .ToList();

      if (points.Count < 2) {
        int finalFanSpeed = fanSpeeds.Count > 0 ? Math.Max(0, fanSpeeds[fanSpeeds.Count - 1]) : 5600;
        points.Clear();
        points.Add(new FanCurvePoint(0, 0));
        points.Add(new FanCurvePoint(Math.Max(1, temperatureMaximum), finalFanSpeed));
      }
      return points;
    }

    static void LoadDefaultFanConfig(string filePath) {
      // 只有包含 "silent" 的路径才使用静音模板，否则使用冷静模板（cool / custom 等）
      bool useSilentDefaults = filePath.IndexOf("silent", StringComparison.OrdinalIgnoreCase) >= 0;
      FanCurveProfile profile = CreateDefaultFanCurveProfile(useSilentDefaults);
      profile.Save(filePath);
      LoadFanConfigFromLists(
          profile.CpuPoints.Select(point => point.Temperature).ToList(),
          profile.CpuPoints.Select(point => point.FanSpeed).ToList(),
          profile.GpuPoints.Select(point => point.Temperature).ToList(),
          profile.GpuPoints.Select(point => point.FanSpeed).ToList());
    }

    static void LoadFanConfig(string filePath) {
      string absoluteFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filePath);
      if (!File.Exists(absoluteFilePath)) {
        //Logger.Info($"{absoluteFilePath} not found.");
        LoadDefaultFanConfig(absoluteFilePath);
        return;
      }

      string[] allLines = File.ReadAllLines(absoluteFilePath);
      if (allLines.Length == 0) {
        LoadDefaultFanConfig(absoluteFilePath);
        return;
      }

      // 判断文件格式：若第一行包含'='则视为新格式，否则为旧CSV格式
      bool isNewFormat = allLines[0].Contains('=');

      if (isNewFormat) {
        var cpuTempList = new List<int>();
        var cpuSpeedList = new List<int>();
        var gpuTempList = new List<int>();
        var gpuSpeedList = new List<int>();

        foreach (string line in allLines) {
          if (string.IsNullOrWhiteSpace(line)) continue;
          int eqIdx = line.IndexOf('=');
          if (eqIdx < 0) continue;
          string key = line.Substring(0, eqIdx).Trim();
          string valueStr = line.Substring(eqIdx + 1).Trim();
          var values = valueStr.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                               .Select(s => int.Parse(s.Trim()))
                               .ToList();

          switch (key) {
            case "Fan_Table_CPU_Temperature_List":
              cpuTempList = values;
              break;
            case "Fan_Table_CPU_Fan_Speed_List":
              cpuSpeedList = values;
              break;
            case "Fan_Table_GPU_Temperature_List":
              gpuTempList = values;
              break;
            case "Fan_Table_GPU_Fan_Speed_List":
              gpuSpeedList = values;
              break;
          }
        }

        // 校验数据完整性
        if (cpuTempList.Count == 0 || cpuSpeedList.Count == 0 ||
            gpuTempList.Count == 0 || gpuSpeedList.Count == 0 ||
            cpuTempList.Count != cpuSpeedList.Count ||
            gpuTempList.Count != gpuSpeedList.Count) {
          Logger.Error($"{absoluteFilePath} invalid new format, regenerating.");
          LoadDefaultFanConfig(absoluteFilePath);
          return;
        }

        LoadFanConfigFromLists(cpuTempList, cpuSpeedList, gpuTempList, gpuSpeedList);
      } else {
        // 旧格式：CPU,Fan1,Fan2,GPU,Fan1,Fan2 多行
        var cpuTempList = new List<int>();
        var cpuSpeedList = new List<int>();
        var gpuTempList = new List<int>();
        var gpuSpeedList = new List<int>();

        try {
          for (int i = 1; i < allLines.Length; i++) // 跳过标题行
          {
            var parts = allLines[i].Split(',');
            if (parts.Length < 6) continue;
            int cpuTemp = int.Parse(parts[0].Trim());
            int cpuFan1 = int.Parse(parts[1].Trim()); // 我们取Fan1作为统一速度
            int gpuTemp = int.Parse(parts[3].Trim());
            int gpuFan1 = int.Parse(parts[4].Trim());

            cpuTempList.Add(cpuTemp);
            cpuSpeedList.Add(cpuFan1);
            gpuTempList.Add(gpuTemp);
            gpuSpeedList.Add(gpuFan1);
          }
        } catch {
          Logger.Error($"{absoluteFilePath} parse error, regenerating.");
          LoadDefaultFanConfig(absoluteFilePath);
          return;
        }

        if (cpuTempList.Count == 0 || gpuTempList.Count == 0) {
          LoadDefaultFanConfig(absoluteFilePath);
          return;
        }

        // 将旧格式转换为新格式并覆盖写入
        var newLines = new List<string>
        {
            "Fan_Table_CPU_Temperature_List=" + string.Join(",", cpuTempList),
            "Fan_Table_CPU_Fan_Speed_List=" + string.Join(",", cpuSpeedList),
            "Fan_Table_GPU_Temperature_List=" + string.Join(",", gpuTempList),
            "Fan_Table_GPU_Fan_Speed_List=" + string.Join(",", gpuSpeedList)
        };
        File.WriteAllLines(absoluteFilePath, newLines);

        LoadFanConfigFromLists(cpuTempList, cpuSpeedList, gpuTempList, gpuSpeedList);
      }
    }

    static void LoadFanConfigFromLists(List<int> cpuTempList, List<int> cpuSpeedList,
                                   List<int> gpuTempList, List<int> gpuSpeedList) {
      lock (CPUTempFanMap) {
        CPUTempFanMap.Clear();
        GPUTempFanMap.Clear();

        for (int i = 0; i < cpuTempList.Count; i++) {
          int speedRpm = cpuSpeedList[i];
          CPUTempFanMap[cpuTempList[i]] = speedRpm; // 双风扇同速
        }

        for (int i = 0; i < gpuTempList.Count; i++) {
          int speedRpm = gpuSpeedList[i];
          GPUTempFanMap[gpuTempList[i]] = speedRpm;
        }
      }
    }

    // Get fan speed for CPU and GPU and return the maximum
    // 使用平滑后的温度查表，保证高中低档响应速度生效；实时档下平滑温度==原始温度
    // 只有对应监控开启且温度已完成初始化时，才参与风扇转速计算
    static int GetFanSpeedForTemperature() {
      if (CPUTempFanMap.Count == 0 || GPUTempFanMap.Count == 0) return 0;

      // 首次获取到真实温度数据前不进行转速控制，fanControlTimer处理-100将直接return
      int resultSpeed = -100;

      if (tempReady && monitorCPU && cpuTempReady) {
        int cpuFanSpeed = GetFanSpeedForSpecificTemperature(smoothedCPUTemp, CPUTempFanMap);
        resultSpeed = Math.Max(resultSpeed, cpuFanSpeed);
      }

      if (tempReady && monitorGPU && gpuTempReady) {
        int gpuFanSpeed = GetFanSpeedForSpecificTemperature(smoothedGPUTemp, GPUTempFanMap);
        resultSpeed = Math.Max(resultSpeed, gpuFanSpeed);
      }

      // 获取不到温度时使用传感器温度备用
      if (monitorCPU && !monitorGPU) {
        if (CPUPower == 0 && isAmbientSensorSupported) {
          resultSpeed = GetFanSpeedForSpecificTemperature(GetFittingTemperature(), CPUTempFanMap);
        }
      }

      return resultSpeed;
    }

    static bool IsBuiltInPreset(string presetKey) {
      return presetKey == "PresetExtreme" || presetKey == "PresetGpuPriority" || presetKey == "PresetLightUse";
    }

    static bool IsMonitorMetricConfig(string configName) {
      return configName == "ShowCPUTemp" || configName == "ShowCPUPower" || configName == "ShowCPUFrequency" ||
             configName == "ShowGPUTemp" || configName == "ShowGPUPower" || configName == "ShowGPUFrequency";
    }

    static void SaveConfig(string configName = null) {
      // 内置预设下调整设置时，不再强制切换到 Custom1，直接保存注册表（不关联任何预设子键）
      try {
        // 六项监控显示开关在自定义预设下只写入当前预设，避免污染内置预设的全局值。
        if (!IsBuiltInPreset(currentPreset) && IsMonitorMetricConfig(configName)) {
          SavePresetToRegistry(currentPreset);
          return;
        }

        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\OmenSuperHub")) {
          if (key != null) {
            if (configName == null) {
              key.SetValue("CurrentPreset", currentPreset);
              key.SetValue("PresetCustom1Name", presetCustom1Name);
              key.SetValue("PresetCustom2Name", presetCustom2Name);
              key.SetValue("PresetCustom3Name", presetCustom3Name);
              key.SetValue("FanTable", fanTable);
              key.SetValue("FanControl", fanControl);
              key.SetValue("TempSensitivity", tempSensitivity);
              key.SetValue("CpuPower", cpuPower);
              key.SetValue("TgpPower", tgpPower);
              key.SetValue("PpabPower", ppabPower);
              key.SetValue("DState", dState);
              if (hasNVIDIAGpu) {
                key.SetValue("GpuCoreOverclock", gpuCoreOverclock);
                key.SetValue("GpuMemoryOverclock", gpuMemoryOverclock);
                key.SetValue("GpuClock", gpuClock);
                key.SetValue("MaxFrameRate", maxFrameRate);
                key.SetValue("DBVersion", DBVersion);
              }
              key.SetValue("AutoStart", autoStart);
              key.SetValue("AlreadyRead", alreadyRead);
              key.SetValue("CustomIcon", customIcon);
              key.SetValue("ColorMode", colorMode);
              key.SetValue("OmenKey", omenKey);
              key.SetValue("OmenKeyAppPath", omenKeyAppPath);
              key.SetValue("OmenKeyAppName", omenKeyAppName);
              key.SetValue("OmenKeyShortcut", omenKeyShortcut);
              key.SetValue("OmenKeyPresetCandidates", omenKeyPresetCandidates);
              if (hasNVIDIAGpu)
                key.SetValue("MonitorGPU", monitorGPU);
              key.SetValue("MonitorCPU", monitorCPU);
              key.SetValue("MonitorFan", monitorFan);
              key.SetValue("MonitorRefreshRate", monitorRefreshRate);
              key.SetValue("TempDisplayMode", tempDisplayMode);
              if (IsBuiltInPreset(currentPreset)) {
                key.SetValue("ShowCPUTemp", showCPUTemp);
                key.SetValue("ShowCPUPower", showCPUPower);
                key.SetValue("ShowCPUFrequency", showCPUFrequency);
                key.SetValue("ShowGPUTemp", showGPUTemp);
                key.SetValue("ShowGPUPower", showGPUPower);
                key.SetValue("ShowGPUFrequency", showGPUFrequency);
              }
              key.SetValue("FloatingBarLoc", floatingBarLoc);
              key.SetValue("FloatingBar", floatingBar);
              key.SetValue("FloatingBarScreen", floatingBarScreen);
              key.SetValue("DataLocalize", dataLocalize);
              key.SetValue("AppLanguage", appLanguage);
              key.SetValue("AutoFanProtect", autoFanProtect);
              key.SetValue("TppPower", tppPower);
              //key.SetValue("PL4Power", powerLimit4);
              key.SetValue("IccMax", iccMax);
              key.SetValue("AcLoadLine", acLoadline);
              key.SetValue("CpuVoltageCoreOffset", cpuVoltageCore);
              key.SetValue("CpuVoltageCacheOffset", cpuVoltageCache);
              key.SetValue("CpuVoltageWarned", cpuVoltageWarned);
              key.SetValue("CpuVoltageResetGuideShown", cpuVoltageResetGuideShown);
              SavePresetToRegistry(currentPreset);
            } else {
              switch (configName) {
                case "CurrentPreset":
                  key.SetValue("CurrentPreset", currentPreset);
                  break;
                case "PresetCustom1Name":
                  key.SetValue("PresetCustom1Name", presetCustom1Name);
                  break;
                case "PresetCustom2Name":
                  key.SetValue("PresetCustom2Name", presetCustom2Name);
                  break;
                case "PresetCustom3Name":
                  key.SetValue("PresetCustom3Name", presetCustom3Name);
                  break;
                case "FanTable":
                  key.SetValue("FanTable", fanTable);
                  break;
                case "FanControl":
                  key.SetValue("FanControl", fanControl);
                  break;
                case "TempSensitivity":
                  key.SetValue("TempSensitivity", tempSensitivity);
                  break;
                case "CpuPower":
                  key.SetValue("CpuPower", cpuPower);
                  break;
                case "GpuCoreOverclock":
                  key.SetValue("GpuCoreOverclock", gpuCoreOverclock);
                  break;
                case "GpuMemoryOverclock":
                  key.SetValue("GpuMemoryOverclock", gpuMemoryOverclock);
                  break;
                case "TgpPower":
                  key.SetValue("TgpPower", tgpPower);
                  break;
                case "PpabPower":
                  key.SetValue("PpabPower", ppabPower);
                  break;
                case "DState":
                  key.SetValue("DState", dState);
                  break;
                case "GpuClock":
                  key.SetValue("GpuClock", gpuClock);
                  break;
                case "MaxFrameRate":
                  key.SetValue("MaxFrameRate", maxFrameRate);
                  break;
                case "DBVersion":
                  key.SetValue("DBVersion", DBVersion);
                  break;
                case "AutoStart":
                  key.SetValue("AutoStart", autoStart);
                  break;
                case "AlreadyRead":
                  key.SetValue("AlreadyRead", alreadyRead);
                  break;
                case "CustomIcon":
                  key.SetValue("CustomIcon", customIcon);
                  break;
                case "ColorMode":
                  key.SetValue("ColorMode", colorMode);
                  break;
                case "OmenKey":
                  key.SetValue("OmenKey", omenKey);
                  break;
                case "OmenKeyAppPath":
                  key.SetValue("OmenKeyAppPath", omenKeyAppPath);
                  break;
                case "OmenKeyAppName":
                  key.SetValue("OmenKeyAppName", omenKeyAppName);
                  break;
                case "OmenKeyShortcut":
                  key.SetValue("OmenKeyShortcut", omenKeyShortcut);
                  break;
                case "OmenKeyPresetCandidates":
                  key.SetValue("OmenKeyPresetCandidates", omenKeyPresetCandidates);
                  break;
                case "MonitorGPU":
                  key.SetValue("MonitorGPU", monitorGPU);
                  break;
                case "MonitorCPU":
                  key.SetValue("MonitorCPU", monitorCPU);
                  break;
                case "MonitorFan":
                  key.SetValue("MonitorFan", monitorFan);
                  break;
                case "MonitorRefreshRate":
                  key.SetValue("MonitorRefreshRate", monitorRefreshRate);
                  break;
                case "TempDisplayMode":
                  key.SetValue("TempDisplayMode", tempDisplayMode);
                  break;
                case "ShowCPUTemp":
                  key.SetValue("ShowCPUTemp", showCPUTemp);
                  break;
                case "ShowCPUPower":
                  key.SetValue("ShowCPUPower", showCPUPower);
                  break;
                case "ShowCPUFrequency":
                  key.SetValue("ShowCPUFrequency", showCPUFrequency);
                  break;
                case "ShowGPUTemp":
                  key.SetValue("ShowGPUTemp", showGPUTemp);
                  break;
                case "ShowGPUPower":
                  key.SetValue("ShowGPUPower", showGPUPower);
                  break;
                case "ShowGPUFrequency":
                  key.SetValue("ShowGPUFrequency", showGPUFrequency);
                  break;
                case "FloatingBarSize":
                  key.SetValue("FloatingBarSize", textSize);
                  break;
                case "FloatingBarLoc":
                  key.SetValue("FloatingBarLoc", floatingBarLoc);
                  break;
                case "FloatingBarScreen":
                  key.SetValue("FloatingBarScreen", floatingBarScreen);
                  break;
                case "FloatingBar":
                  key.SetValue("FloatingBar", floatingBar);
                  break;
                case "DataLocalize":
                  key.SetValue("DataLocalize", dataLocalize);
                  break;
                case "TppPower":
                  key.SetValue("TppPower", tppPower);
                  break;
                case "PL4Power":
                  //key.SetValue("PL4Power", powerLimit4);
                  break;
                case "IccMax":
                  key.SetValue("IccMax", iccMax);
                  break;
                case "AcLoadLine":
                  key.SetValue("AcLoadLine", acLoadline);
                  break;
                case "CpuVoltageCoreOffset":
                  key.SetValue("CpuVoltageCoreOffset", cpuVoltageCore);
                  break;
                case "CpuVoltageCacheOffset":
                  key.SetValue("CpuVoltageCacheOffset", cpuVoltageCache);
                  break;
                case "CpuVoltageWarned":
                  key.SetValue("CpuVoltageWarned", cpuVoltageWarned);
                  break;
                case "CpuVoltageResetGuideShown":
                  key.SetValue("CpuVoltageResetGuideShown", cpuVoltageResetGuideShown);
                  break;
                case "AppLanguage":
                  key.SetValue("AppLanguage", appLanguage);
                  break;
                case "AutoFanProtect":
                  key.SetValue("AutoFanProtect", autoFanProtect);
                  break;
              }
              if (configName == "FanTable" || configName == "FanControl" || configName == "TempSensitivity" || configName == "CpuPower" || configName == "TgpPower" || configName == "PpabPower" || configName == "DState" || configName == "GpuClock" || configName == "MaxFrameRate" || configName == "TppPower" || configName == "IccMax" || configName == "AcLoadLine" || configName == "CpuVoltageCoreOffset" || configName == "CpuVoltageCacheOffset" ||
                  configName == "MonitorCPU" || configName == "MonitorGPU" || configName == "MonitorFan" || configName == "MonitorRefreshRate" || configName == "TempDisplayMode" ||
                   configName == "GpuCoreOverclock" || configName == "GpuMemoryOverclock") {
                SavePresetToRegistry(currentPreset);
              }
            }
          }
        }
      } catch (Exception ex) {
        Logger.Error($"Error saving configuration: {ex.Message}");
      }
    }

    /// <summary>
    /// 将指定预设的字段值加载到内存变量。
    /// 内置预设直接从主注册表键读取；自定义预设从各自子键读取。
    /// 不执行任何硬件操作，不更新 UI。
    /// </summary>
    static void LoadPresetFields(string presetKey) {
      try {
        if (presetKey == "PresetExtreme" || presetKey == "PresetGpuPriority" || presetKey == "PresetLightUse") {
          using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
            if (key == null) return;
            fanTable = (string)key.GetValue("FanTable", fanTable);
            fanControl = (string)key.GetValue("FanControl", "auto");
            tempSensitivity = (string)key.GetValue("TempSensitivity", "high");
            cpuPower = (string)key.GetValue("CpuPower", "null");
            gpuCoreOverclock = (int)key.GetValue("GpuCoreOverclock", -1);
            gpuMemoryOverclock = (int)key.GetValue("GpuMemoryOverclock", -1);
            tgpPower = (string)key.GetValue("TgpPower", "on");
            ppabPower = (string)key.GetValue("PpabPower", "on");
            dState = (string)key.GetValue("DState", "normal");
            gpuClock = (int)key.GetValue("GpuClock", 0);
            maxFrameRate = (int)key.GetValue("MaxFrameRate", -1);
            tppPower = (string)key.GetValue("TppPower", "null");
            iccMax = (string)key.GetValue("IccMax", "null");
            acLoadline = (string)key.GetValue("AcLoadLine", "null");
            cpuVoltageCore = (string)key.GetValue("CpuVoltageCoreOffset", cpuVoltageCore);
            cpuVoltageCache = (string)key.GetValue("CpuVoltageCacheOffset", cpuVoltageCache);
          }
        } else {
          // 自定义预设：从子键读取
          using (RegistryKey key = Registry.CurrentUser.OpenSubKey($@"Software\OmenSuperHub\{presetKey}")) {
            if (key == null) return;
            fanTable = (string)key.GetValue("FanTable", fanTable);
            fanControl = (string)key.GetValue("FanControl", fanControl);
            tempSensitivity = (string)key.GetValue("TempSensitivity", tempSensitivity);
            cpuPower = (string)key.GetValue("CpuPower", cpuPower);
            gpuCoreOverclock = (int)key.GetValue("GpuCoreOverclock", -1);
            gpuMemoryOverclock = (int)key.GetValue("GpuMemoryOverclock", -1);
            tgpPower = (string)key.GetValue("TgpPower", tgpPower);
            ppabPower = (string)key.GetValue("PpabPower", ppabPower);
            dState = (string)key.GetValue("DState", dState);
            gpuClock = (int)key.GetValue("GpuClock", gpuClock);
            maxFrameRate = (int)key.GetValue("MaxFrameRate", maxFrameRate);
            tppPower = (string)key.GetValue("TppPower", tppPower);
            iccMax = (string)key.GetValue("IccMax", iccMax);
            acLoadline = (string)key.GetValue("AcLoadLine", acLoadline);
            cpuVoltageCore = (string)key.GetValue("CpuVoltageCoreOffset", cpuVoltageCore);
            cpuVoltageCache = (string)key.GetValue("CpuVoltageCacheOffset", cpuVoltageCache);
            monitorCPU = Convert.ToBoolean(key.GetValue("MonitorCPU", monitorCPU));
            if (hasNVIDIAGpu)
              monitorGPU = Convert.ToBoolean(key.GetValue("MonitorGPU", monitorGPU));
            monitorFan = Convert.ToBoolean(key.GetValue("MonitorFan", monitorFan));
            monitorRefreshRate = (string)key.GetValue("MonitorRefreshRate", monitorRefreshRate);
            tempDisplayMode = (string)key.GetValue("TempDisplayMode", tempDisplayMode);
          }
        }
      } catch (Exception ex) {
        Logger.Error($"LoadPresetFields({presetKey}): {ex.Message}");
      }
    }

    static void LoadMonitorMetricSettings(string presetKey) {
      bool globalShowCPUTemp = true;
      bool globalShowCPUPower = true;
      bool globalShowCPUFrequency = false;
      bool globalShowGPUTemp = true;
      bool globalShowGPUPower = true;
      bool globalShowGPUFrequency = false;

      try {
        using (RegistryKey globalKey = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
          if (globalKey != null) {
            globalShowCPUTemp = Convert.ToBoolean(globalKey.GetValue("ShowCPUTemp", true));
            globalShowCPUPower = Convert.ToBoolean(globalKey.GetValue("ShowCPUPower", true));
            globalShowCPUFrequency = Convert.ToBoolean(globalKey.GetValue("ShowCPUFrequency", false));
            globalShowGPUTemp = Convert.ToBoolean(globalKey.GetValue("ShowGPUTemp", true));
            globalShowGPUPower = Convert.ToBoolean(globalKey.GetValue("ShowGPUPower", true));
            globalShowGPUFrequency = Convert.ToBoolean(globalKey.GetValue("ShowGPUFrequency", false));
          }
        }

        if (IsBuiltInPreset(presetKey)) {
          showCPUTemp = globalShowCPUTemp;
          showCPUPower = globalShowCPUPower;
          showCPUFrequency = globalShowCPUFrequency;
          showGPUTemp = globalShowGPUTemp;
          showGPUPower = globalShowGPUPower;
          showGPUFrequency = globalShowGPUFrequency;
          return;
        }

        using (RegistryKey presetKeyHandle = Registry.CurrentUser.OpenSubKey($@"Software\OmenSuperHub\{presetKey}")) {
          showCPUTemp = Convert.ToBoolean(presetKeyHandle?.GetValue("ShowCPUTemp", globalShowCPUTemp) ?? globalShowCPUTemp);
          showCPUPower = Convert.ToBoolean(presetKeyHandle?.GetValue("ShowCPUPower", globalShowCPUPower) ?? globalShowCPUPower);
          showCPUFrequency = Convert.ToBoolean(presetKeyHandle?.GetValue("ShowCPUFrequency", globalShowCPUFrequency) ?? globalShowCPUFrequency);
          showGPUTemp = Convert.ToBoolean(presetKeyHandle?.GetValue("ShowGPUTemp", globalShowGPUTemp) ?? globalShowGPUTemp);
          showGPUPower = Convert.ToBoolean(presetKeyHandle?.GetValue("ShowGPUPower", globalShowGPUPower) ?? globalShowGPUPower);
          showGPUFrequency = Convert.ToBoolean(presetKeyHandle?.GetValue("ShowGPUFrequency", globalShowGPUFrequency) ?? globalShowGPUFrequency);
        }
      } catch (Exception ex) {
        Logger.Error($"LoadMonitorMetricSettings({presetKey}): {ex.Message}");
      }
    }

    static void UpdateMonitorMetricCheckedStates() {
      SetMenuItemChecked("showCPUTempGroup", Strings.MonitorCpuTempLabel, showCPUTemp);
      SetMenuItemChecked("showCPUPowerGroup", Strings.MonitorCpuPowerLabel, showCPUPower);
      SetMenuItemChecked("showCPUFrequencyGroup", Strings.MonitorCpuFrequencyLabel, showCPUFrequency);
      SetMenuItemChecked("showGPUTempGroup", Strings.MonitorGpuTempLabel, showGPUTemp);
      SetMenuItemChecked("showGPUPowerGroup", Strings.MonitorGpuPowerLabel, showGPUPower);
      SetMenuItemChecked("showGPUFrequencyGroup", Strings.MonitorGpuFrequencyLabel, showGPUFrequency);
    }

    // 启动早期只读取监控子进程所需配置，避免等待完整 RestoreConfig 后才创建子进程。
    static void LoadStartupMonitorSettings() {
      try {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
          if (key == null)
            return;

          string presetKey = (string)key.GetValue("CurrentPreset", "");
          if (presetKey == "PresetCustom1" || presetKey == "PresetCustom2" || presetKey == "PresetCustom3") {
            using (RegistryKey customKey = Registry.CurrentUser.OpenSubKey($@"Software\OmenSuperHub\{presetKey}")) {
              if (customKey != null) {
                ReadStartupMonitorValues(customKey);
                return;
              }
            }
          }
          ReadStartupMonitorValues(key);
        }
      } catch (Exception ex) {
        Logger.Error($"LoadStartupMonitorSettings: {ex.Message}");
      }
    }

    static void ReadStartupMonitorValues(RegistryKey key) {
      monitorCPU = Convert.ToBoolean(key.GetValue("MonitorCPU", monitorCPU));
      monitorGPU = Convert.ToBoolean(key.GetValue("MonitorGPU", monitorGPU));
      monitorRefreshRate = (string)key.GetValue("MonitorRefreshRate", monitorRefreshRate);
      tempDisplayMode = (string)key.GetValue("TempDisplayMode", tempDisplayMode);
    }

    /// <summary>
    /// 将当前内存中的预设字段应用到硬件，并同步更新菜单勾选状态。
    /// 不读写注册表，可以在启动恢复和运行时切换预设时复用。
    /// </summary>
    static void ApplyPresetSettings(string presetKey) {
      // 此后最大帧率以当前预设或注册表配置为准，后台驱动查询不得再覆盖。
      maxFrameRateConfigRestored = true;
      // 自定义预设特有字段：监控项、温度显示模式等
      if (presetKey == "Restore" || presetKey == "PresetCustom1" || presetKey == "PresetCustom2" || presetKey == "PresetCustom3") {
        if (presetKey == "Restore") {
          try {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
              // Restore时已经判断过key
              if (key != null) {
                // 硬件监控：内置预设从主键读取，自定义预设已由 LoadPresetFields 覆盖
                if (currentPreset == "PresetExtreme" || currentPreset == "PresetGpuPriority" || currentPreset == "PresetLightUse") {
                  monitorCPU = Convert.ToBoolean(key.GetValue("MonitorCPU", true));
                  if (hasNVIDIAGpu)
                    monitorGPU = Convert.ToBoolean(key.GetValue("MonitorGPU", true));
                  else
                    monitorGPU = false;
                  monitorFan = Convert.ToBoolean(key.GetValue("MonitorFan", false));
                  monitorRefreshRate = (string)key.GetValue("MonitorRefreshRate", "low");
                  tempDisplayMode = (string)key.GetValue("TempDisplayMode", "smoothed");
                }
              }
            }
          } catch (Exception ex) {
            Logger.Error($"RestoreConfig: {ex.Message}");
          }
        }

        UpdateCheckedState("monitorCPUGroup", monitorCPU ? Strings.MonitorCpuOn : Strings.MonitorCpuOff);
        UpdateCheckedState("monitorGPUGroup", monitorGPU ? Strings.MonitorGpuOn : Strings.MonitorGpuOff);
        UpdateCheckedState("monitorFanGroup", monitorFan ? Strings.MonitorFanOn : Strings.MonitorFanOff);

        bool wasMonitorRunning = hwMonitorProcess != null && !hwMonitorProcess.HasExited;
        if (monitorCPU || monitorGPU) {
          if (!wasMonitorRunning) {
            cpuTempReady = gpuTempReady = tempReady = false;
            StartHardwareMonitor();
          } else {
            if (!monitorCPU) { cpuTempReady = false; rawPowerCPU = 0f; CPUPower = 0f; }
            if (!monitorGPU) { gpuTempReady = false; rawPowerGPU = 0f; GPUPower = 0f; }
            SetCpuMonitorState(monitorCPU);
            SetGpuMonitorState(monitorGPU);
          }
        } else {
          if (wasMonitorRunning) {
            cpuTempReady = gpuTempReady = tempReady = false;
            StopHardwareMonitor();
          }
        }

        switch (monitorRefreshRate) {
          case "high":
            tooltipUpdateTimer.Interval = 250; SetMonitorInterval(250);
            UpdateCheckedState("monitorRefreshGroup", Strings.MonitorRefreshHigh);
            break;
          default:
            monitorRefreshRate = "low";
            tooltipUpdateTimer.Interval = 1000; SetMonitorInterval(1000);
            UpdateCheckedState("monitorRefreshGroup", Strings.MonitorRefreshLow);
            break;
        }

        UpdateCheckedState("tempDisplayGroup", tempDisplayMode == "raw" ? Strings.TempRaw : Strings.TempSmoothed);
        if (tempDisplayMode != "raw") tempDisplayMode = "smoothed";
      }

      // 风扇曲线
      if (fanTable.Contains("cool")) {
        LoadFanConfig("cool.txt");
        UpdateCheckedState("fanTableGroup", Strings.FanCoolMode);
      } else if (fanTable.Contains("silent")) {
        LoadFanConfig("silent.txt");
        UpdateCheckedState("fanTableGroup", Strings.FanSilentMode);
      } else if (fanTable.Contains("custom")) {
        LoadFanConfig("custom.txt");
        UpdateCheckedState("fanTableGroup", Strings.FanCustomMode);
      }

      // 风扇控制模式
      if (fanControl == "auto") {
        SetMaxFanSpeedOff();
        fanControlTimer.Change(0, 1000);
        UpdateCheckedState("fanControlGroup", Strings.FanAuto);
      } else if (fanControl.Contains("max")) {
        SetMaxFanSpeedOn();
        fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
        UpdateCheckedState("fanControlGroup", Strings.FanMax);
      } else if (fanControl.Contains(" RPM")) {
        SetMaxFanSpeedOff();
        fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
        int rpmValue = int.Parse(fanControl.Replace(" RPM", "").Trim());
        SetFanLevel(rpmValue / 100, rpmValue / 100, Is3FanNb);
        if (fanTrackBar != null) fanTrackBar.Value = rpmValue / 100;
        UpdateCheckedState("fanControlGroup", Strings.SetFanSpeedSlider);
      }

      // 风扇响应速度
      switch (tempSensitivity) {
        case "realtime": respondSpeed = 1; UpdateCheckedState("tempSensitivityGroup", Strings.FanRespRealtime); break;
        case "high": respondSpeed = 0.4f; UpdateCheckedState("tempSensitivityGroup", Strings.FanRespHigh); break;
        case "medium": respondSpeed = 0.1f; UpdateCheckedState("tempSensitivityGroup", Strings.FanRespMedium); break;
        case "low": respondSpeed = 0.04f; UpdateCheckedState("tempSensitivityGroup", Strings.FanRespLow); break;
      }

      // CPU 功耗
      if (isCPUPowerControlSupported) {
        if (cpuPower == "null") {
          UpdateCheckedState("cpuPowerGroup", Strings.NotSet);
        } else if (cpuPower == "max") {
          SetCpuPowerLimit(254);
          if (cpuPowerTrackBar != null) cpuPowerTrackBar.Value = 254;
          UpdateCheckedState("cpuPowerGroup", Strings.SetCpuPowerSlider);
        } else if (cpuPower.Contains(" W")) {
          int value = int.Parse(cpuPower.Replace(" W", "").Trim());
          if (value >= 5 && value <= 254) {
            SetCpuPowerLimit((byte)value);
            if (cpuPowerTrackBar != null) cpuPowerTrackBar.Value = value;
            UpdateCheckedState("cpuPowerGroup", Strings.SetCpuPowerSlider);
          }
        }
      }

      // CPU 降电压：BIOS 仅 Core，XTU 直连 XTU3SERVICE；首次确认前不自动写入
      if (CpuVoltageService.ParseOffset(cpuVoltageCore) == null)
        UpdateCheckedState("cpuVoltageCoreGroup", Strings.NotSet);
      if (CpuVoltageService.ParseOffset(cpuVoltageCache) == null)
        UpdateCheckedState("cpuVoltageCacheGroup", Strings.NotSet);
      CpuVoltageService.ApplyFromConfigAsync();

      // GPU 电源状态
      SetGpuPowerState(tgpPower == "on", ppabPower == "on", dState == "normal" ? 1 : 2);
      UpdateCheckedState("tgpPowerGroup", tgpPower == "on" ? Strings.Enable : Strings.Disable);
      UpdateCheckedState("ppabPowerGroup", ppabPower == "on" ? Strings.Enable : Strings.Disable);
      UpdateCheckedState("dStateGroup", dState == "normal" ? Strings.Standard : Strings.LowPower);

      // NVIDIA 专属
      if (hasNVIDIAGpu) {
        if (gpuCoreOverclockTrackBar != null) {
          int coreValue = gpuCoreOverclock >= 0 ? gpuCoreOverclock : 0;
          int coreIndex = Math.Max(gpuCoreOverclockTrackBar.Minimum, Math.Min(gpuCoreOverclockTrackBar.Maximum, coreValue / 15));
          gpuCoreOverclockTrackBar.Value = coreIndex;
          gpuCoreOverclockValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{coreIndex * 15} MHz");
        }
        if (gpuMemoryOverclockTrackBar != null) {
          int memValue = gpuMemoryOverclock >= 0 ? gpuMemoryOverclock : 0;
          int memIndex = Math.Max(gpuMemoryOverclockTrackBar.Minimum, Math.Min(gpuMemoryOverclockTrackBar.Maximum, memValue / 100));
          gpuMemoryOverclockTrackBar.Value = memIndex;
          gpuMemoryOverclockValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{memIndex * 100} MHz");
        }

        if (gpuCoreOverclock < 0) {
          UpdateCheckedState("gpuCoreOverclockGroup", Strings.NotSet);
        } else {
          System.Threading.Tasks.Task.Run(() => SetCoreClockOffset(gpuCoreOverclock));
          UpdateCheckedState("gpuCoreOverclockGroup", Strings.SetGpuCoreOverclockSlider);
        }

        if (gpuMemoryOverclock < 0) {
          UpdateCheckedState("gpuMemoryOverclockGroup", Strings.NotSet);
        } else {
          System.Threading.Tasks.Task.Run(() => SetMemoryClockOffset(gpuMemoryOverclock));
          UpdateCheckedState("gpuMemoryOverclockGroup", Strings.SetGpuMemoryOverclockSlider);
        }

        if (gpuClockTrackBar != null) {
          if (gpuClock < gpuClockTrackBar.Minimum * 10) {
            System.Threading.Tasks.Task.Run(() => SetGPUClockReset());
            UpdateCheckedState("gpuClockGroup", Strings.Unlimited);
          } else {
            // 先按滑块范围及 10 MHz 粒度规范化，避免把越界旧配置直接下发给硬件。
            int clockToApply = Math.Min(gpuClock, gpuClockTrackBar.Maximum * 10) / 10 * 10;
            gpuClock = clockToApply;
            gpuClockTrackBar.Value = clockToApply / 10;
            gpuClockValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{clockToApply} MHz");

            // 使用局部快照，避免异步任务读取到后续变化的静态配置。
            int clockSnapshot = clockToApply;
            System.Threading.Tasks.Task.Run(() => SetGPUClockLimit(clockSnapshot));
            SaveConfig("GpuClock");
            UpdateCheckedState("gpuClockGroup", Strings.SetGpuClockSlider);
          }
        }

        if (nvidiaApiAvailable && maxFrameRateTrackBar != null) {
          if (maxFrameRate >= 0) {
            System.Threading.Tasks.Task.Run(() => NvApiWrapper.NVAPI_SetMaxFrameRate(maxFrameRate));
            maxFrameRateTrackBar.Value = FrameRateToIndex(maxFrameRate);
            UpdateCheckedState("maxFrameRateGroup", Strings.SetMaxFrameRateSlider);
          } else {
            // 驱动值由后台查询提供，避免在配置恢复主线程再次调用 NVAPI。
            if (driverMaxFrameRate >= 0)
              maxFrameRateTrackBar.Value = FrameRateToIndex(driverMaxFrameRate);
            UpdateCheckedState("maxFrameRateGroup", Strings.NotSet);
          }
        }
      }

      // IccMax
      ApplyIccMaxFromConfig();

      // AC Loadline
      if (acLoadline == "null") {
        UpdateCheckedState("acLoadLineGroup", Strings.NotSet);
      } else if (int.TryParse(acLoadline, out int llVal) && llVal >= 1) {
        SetLoadLine(llVal);
        UpdateCheckedState("acLoadLineGroup", (180 - 10 * llVal).ToString());
      }

      // TPP 延迟 1s 应用，避免与其他设置冲突
      string tppSnapshot = tppPower;
      System.Threading.Tasks.Task.Delay(1000).ContinueWith(_ => {
        if (tppSnapshot == "null") {
          UpdateCheckedState("tppPowerGroup", Strings.NotSet);
        } else if (tppSnapshot == "max") {
          SetConcurrentTdp(254);
          if (tppTrackBar != null) tppTrackBar.Value = 254;
        } else if (tppSnapshot.Contains(" W")) {
          int value = int.Parse(tppSnapshot.Replace(" W", "").Trim());
          if (value >= 20 && value <= 254) {
            SetConcurrentTdp((byte)value);
            if (tppTrackBar != null) tppTrackBar.Value = value;
            UpdateCheckedState("tppPowerGroup", Strings.SetTppSlider);
          }
        }
      });
    }

    /// <summary>
    /// 切换预设时调用。设置内置预设的默认字段值（或从注册表读取自定义预设），
    /// 保存到注册表，然后应用到硬件。
    /// </summary>
    static void applyPresetLogic(string targetPreset) {
      currentPreset = targetPreset;

      if (targetPreset == "PresetExtreme" || targetPreset == "PresetGpuPriority" || targetPreset == "PresetLightUse") {
        // 内置预设：先写入默认值，再走通用保存路径
        int targetPL1Perf = (platformSettings?.NbPL1UpperBoundPerformance > 0) ? platformSettings.NbPL1UpperBoundPerformance : 160;
        int targetPL1Default = (platformSettings?.NbPL1UpperBoundDefault > 0) ? platformSettings.NbPL1UpperBoundDefault : 55;

        fanTable = "cool"; fanControl = "auto"; tempSensitivity = "high";
        tgpPower = "on"; ppabPower = "on"; dState = "normal";
        gpuCoreOverclock = 120; gpuMemoryOverclock = targetPreset == "PresetExtreme" ? 400 : 0;
        gpuClock = 0; iccMax = "null"; acLoadline = "null";

        switch (targetPreset) {
          case "PresetExtreme":
            cpuPower = $"{targetPL1Perf} W";
            tppPower = $"{targetPL1Perf} W";
            maxFrameRate = 0;
            break;
          case "PresetGpuPriority":
            cpuPower = $"{targetPL1Default} W";
            tppPower = $"{targetPL1Perf} W";
            maxFrameRate = 0;
            break;
          case "PresetLightUse":
            fanTable = "silent";
            cpuPower = $"{(int)(targetPL1Default * 0.6)} W";
            tppPower = "null";
            tgpPower = "off"; ppabPower = "off";
            maxFrameRate = 60;
            break;
        }
      } else {
        // 自定义预设：从注册表读取
        LoadPresetFields(targetPreset);
      }

      LoadMonitorMetricSettings(targetPreset);
      UpdateMonitorMetricCheckedStates();
      if (IsBuiltInPreset(targetPreset))
        SaveConfig();                                        // 内置预设沿用主键保存路径
      else
        SaveConfig("CurrentPreset");                         // 切换自定义预设时只记录当前项，不回写旧配置
      var item = FindMenuItemByName(trayIcon.ContextMenuStrip.Items, currentPreset);
      if (item != null)
        UpdateCheckedState("presetsGroup", null, item);
      ApplyPresetSettings(targetPreset);                                 // 应用到硬件 + 刷新其余菜单
      UpdateTrayIconText();
      UpdateFloatingText();
    }

    /// <summary>
    /// 启动时从注册表还原全部配置，包含预设字段和所有非预设配置项。
    /// 仅在程序初始化阶段调用一次。
    /// </summary>
    static void RestoreConfig() {
      try {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
          if (key == null) {
            // 全新安装，无注册表键：应用默认预设
            applyPresetLogic(platformSettings != null ? "PresetExtreme" : "PresetCustom1");
            return;
          }

          // ── 预设字段 ─────────────────────────────────────────────────────────
          currentPreset = (string)key.GetValue("CurrentPreset", platformSettings != null ? "PresetExtreme" : "PresetCustom1");
          presetCustom1Name = (string)key.GetValue("PresetCustom1Name", Strings.PresetCustom1);
          presetCustom2Name = (string)key.GetValue("PresetCustom2Name", Strings.PresetCustom2);
          presetCustom3Name = (string)key.GetValue("PresetCustom3Name", Strings.PresetCustom3);

          // 旧版升级兼容：不存在 CurrentPreset 键时迁移
          if (key.GetValue("CurrentPreset") == null) {
            currentPreset = "PresetCustom1";
            SavePresetToRegistry(currentPreset);
            SaveConfig("CurrentPreset");
          }

          // 内置预设：先按预设逻辑写入默认字段，再用注册表已保存的值覆盖
          // 自定义预设：直接从子键读取
          if (currentPreset == "PresetExtreme" || currentPreset == "PresetGpuPriority" || currentPreset == "PresetLightUse") {
            int targetPL1Perf = (platformSettings?.NbPL1UpperBoundPerformance > 0) ? platformSettings.NbPL1UpperBoundPerformance : 160;
            int targetPL1Default = (platformSettings?.NbPL1UpperBoundDefault > 0) ? platformSettings.NbPL1UpperBoundDefault : 55;
            fanTable = "cool"; fanControl = "auto"; tempSensitivity = "high";
            tgpPower = "on"; ppabPower = "on"; dState = "normal";
            gpuCoreOverclock = 120; gpuMemoryOverclock = currentPreset == "PresetExtreme" ? 400 : 0;
            gpuClock = 0; iccMax = "null"; acLoadline = "null";
            cpuVoltageCore = "null"; cpuVoltageCache = "null";
            switch (currentPreset) {
              case "PresetExtreme":
                cpuPower = $"{targetPL1Perf} W"; tppPower = $"{targetPL1Perf} W"; maxFrameRate = 0;
                break;
              case "PresetGpuPriority":
                cpuPower = $"{targetPL1Default} W"; tppPower = $"{targetPL1Perf} W"; maxFrameRate = 0;
                break;
              case "PresetLightUse":
                fanTable = "silent";
                cpuPower = $"{(int)(targetPL1Default * 0.6)} W"; tppPower = "null";
                tgpPower = "off"; ppabPower = "off"; maxFrameRate = 60;
                break;
            }
            // 用注册表中已保存的值覆盖（上次修改过的字段会被保留）
            fanTable = (string)key.GetValue("FanTable", fanTable);
            fanControl = (string)key.GetValue("FanControl", fanControl);
            tempSensitivity = (string)key.GetValue("TempSensitivity", tempSensitivity);
            cpuPower = (string)key.GetValue("CpuPower", cpuPower);
            gpuCoreOverclock = (int)key.GetValue("GpuCoreOverclock", gpuCoreOverclock);
            gpuMemoryOverclock = (int)key.GetValue("GpuMemoryOverclock", gpuMemoryOverclock);
            tgpPower = (string)key.GetValue("TgpPower", tgpPower);
            ppabPower = (string)key.GetValue("PpabPower", ppabPower);
            dState = (string)key.GetValue("DState", dState);
            gpuClock = (int)key.GetValue("GpuClock", gpuClock);
            maxFrameRate = (int)key.GetValue("MaxFrameRate", maxFrameRate);
            tppPower = (string)key.GetValue("TppPower", tppPower);
            iccMax = (string)key.GetValue("IccMax", iccMax);
            acLoadline = (string)key.GetValue("AcLoadLine", acLoadline);
            cpuVoltageCore = (string)key.GetValue("CpuVoltageCoreOffset", cpuVoltageCore);
            cpuVoltageCache = (string)key.GetValue("CpuVoltageCacheOffset", cpuVoltageCache);
          } else {
            LoadPresetFields(currentPreset);
          }
          cpuVoltageWarned = (int)key.GetValue("CpuVoltageWarned", 0);
          cpuVoltageResetGuideShown = (int)key.GetValue("CpuVoltageResetGuideShown", 0);
          LoadMonitorMetricSettings(currentPreset);

          var item = FindMenuItemByName(trayIcon.ContextMenuStrip.Items, currentPreset);
          if (item != null)
            UpdateCheckedState("presetsGroup", null, item);
          ApplyPresetSettings("Restore");

          // ── DB 版本（仅启动时处理）────────────────────────────────────────────
          if (hasNVIDIAGpu && performanceControlMenu.Enabled) {
            DBVersion = (int)key.GetValue("DBVersion", 2);
            switch (DBVersion) {
              case 1:
                if (IsAbove50Series() || !powerOnline || !CheckDBVersion(1)) {
                  DBVersion = 2;
                  ChangeDBState(true);
                  UpdateCheckedState("DBGroup", Strings.DbNormal);
                } else {
                  countDB = countDBInit + 60;
                  // 启用DB驱动
                  ChangeDBState(true);
                  SetGpuPowerState(true, true);
                  performanceControlMenu.Enabled = false;
                  performanceControlMenu.ToolTipText = Strings.UnavailableReasonTip(countDB + 1);
                  UpdateCheckedState("DBGroup", Strings.DbUnlocked);
                }
                break;
              case 2:
                UpdateCheckedState("DBGroup", Strings.DbNormal);
                // 正常模式仍确保 NPCF 启用，但外部 pnputil 不再阻塞托盘和配置恢复。
                System.Threading.Tasks.Task.Run(() => {
                  try {
                    ChangeDBState(true);
                  } catch (Exception ex) {
                    Logger.Error($"后台恢复 DB 正常状态失败: {ex.Message}");
                  }
                });
                break;
            }
          }

          // ── 非预设配置项 ──────────────────────────────────────────────────────
          autoStart = (string)key.GetValue("AutoStart", "off");
          if (autoStart == "on") {
            System.Threading.Tasks.Task.Run(() => AutoStartEnable());
            UpdateCheckedState("autoStartGroup", Strings.Enable);
          } else {
            UpdateCheckedState("autoStartGroup", Strings.Disable);
          }

          alreadyRead = (int)key.GetValue("AlreadyRead", 0);

          customIcon = (string)key.GetValue("CustomIcon", "original");
          switch (customIcon) {
            case "original": trayIcon.Icon = Properties.Resources.smallfan; UpdateCheckedState("customIconGroup", Strings.IconOriginal); break;
            case "custom": SetCustomIcon(); UpdateCheckedState("customIconGroup", Strings.IconCustom); break;
            case "dynamic": UpdateDynamicIcon(); UpdateCheckedState("customIconGroup", Strings.IconDynamic); break;
          }

          omenKey = (string)key.GetValue("OmenKey", OmenKeyActions.Default);
          omenKeyAppPath = (string)key.GetValue("OmenKeyAppPath", "");
          omenKeyAppName = (string)key.GetValue("OmenKeyAppName", "");
          omenKeyShortcut = (string)key.GetValue("OmenKeyShortcut", "");
          omenKeyPresetCandidates = (string)key.GetValue("OmenKeyPresetCandidates", GetDefaultOmenKeyPresetCandidates());
          GetOmenKeyPresetCandidateKeys();
          RestoreOmenKeyAction();

          textSize = (int)key.GetValue("FloatingBarSize", 40);
          if (textSizeTrackBar != null) textSizeTrackBar.Value = textSize / 4;

          floatingBarLoc = (string)key.GetValue("FloatingBarLoc", "left");
          UpdateCheckedState("floatingBarLocGroup", floatingBarLoc == "left" ? Strings.FloatingLocLeft : Strings.FloatingLocRight);

          floatingBarScreen = (string)key.GetValue("FloatingBarScreen", "");
          floatingBar = (string)key.GetValue("FloatingBar", "off");
          if (floatingBar == "on") {
            uiContext.Post(_ => {
              ShowFloatingForm();
            }, null);
            UpdateCheckedState("floatingBarGroup", Strings.FloatingShow);
          } else {
            uiContext.Post(_ => {
              CloseFloatingForm();
            }, null);
            UpdateCheckedState("floatingBarGroup", Strings.FloatingHide);
          }

          dataLocalize = (string)key.GetValue("DataLocalize", "off");
          UpdateCheckedState("dataLocalizeGroup", dataLocalize == "on" ? Strings.Enable : Strings.Disable);

          autoFanProtect = (string)key.GetValue("AutoFanProtect", "on");
          UpdateCheckedState("autoFanProtectGroup", autoFanProtect == "on" ? Strings.FanAutoProtectOn : Strings.FanAutoProtectOff);

          UpdateMonitorMetricCheckedStates();

          appLanguage = (string)key.GetValue("AppLanguage", "zh-CN");
          RestoreLanguageChecked();
        }
      } catch (Exception ex) {
        Logger.Error($"RestoreConfig: {ex.Message}");
      }
    }

    /// <summary>
    /// 将自定义预设的当前字段值持久化到注册表子键。
    /// 内置预设不需要单独子键，直接跳过。
    /// </summary>
    static void SavePresetToRegistry(string presetKey) {
      if (presetKey == "PresetExtreme" || presetKey == "PresetGpuPriority" || presetKey == "PresetLightUse") return;
      try {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey($@"Software\OmenSuperHub\{presetKey}")) {
          if (key == null) return;
          key.SetValue("FanTable", fanTable);
          key.SetValue("FanControl", fanControl);
          key.SetValue("TempSensitivity", tempSensitivity);
          key.SetValue("CpuPower", cpuPower);
          key.SetValue("TgpPower", tgpPower);
          key.SetValue("PpabPower", ppabPower);
          key.SetValue("DState", dState);
          key.SetValue("GpuCoreOverclock", gpuCoreOverclock);
          key.SetValue("GpuMemoryOverclock", gpuMemoryOverclock);
          key.SetValue("GpuClock", gpuClock);
          key.SetValue("MaxFrameRate", maxFrameRate);
          key.SetValue("TppPower", tppPower);
          key.SetValue("IccMax", iccMax);
          key.SetValue("AcLoadLine", acLoadline);
          key.SetValue("CpuVoltageCoreOffset", cpuVoltageCore);
          key.SetValue("CpuVoltageCacheOffset", cpuVoltageCache);
          key.SetValue("MonitorCPU", monitorCPU);
          if (hasNVIDIAGpu)
            key.SetValue("MonitorGPU", monitorGPU);
          key.SetValue("MonitorFan", monitorFan);
          key.SetValue("MonitorRefreshRate", monitorRefreshRate);
          key.SetValue("TempDisplayMode", tempDisplayMode);
          key.SetValue("ShowCPUTemp", showCPUTemp);
          key.SetValue("ShowCPUPower", showCPUPower);
          key.SetValue("ShowCPUFrequency", showCPUFrequency);
          key.SetValue("ShowGPUTemp", showGPUTemp);
          key.SetValue("ShowGPUPower", showGPUPower);
          key.SetValue("ShowGPUFrequency", showGPUFrequency);
        }
      } catch { }
    }
  }
}
