using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class LightingProfileLoadResult
    {
        public LightingProfile Profile { get; set; }
        public bool LoadedFromDisk { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    internal sealed class LightingProfileStore
    {
        private readonly object saveSync = new object();
        private readonly JsonSerializerSettings serializerSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include,
            Converters = new List<JsonConverter> { new StringEnumConverter() }
        };

        readonly string rootPath;

        public LightingProfileStore()
            : this(null)
        {
        }

        internal LightingProfileStore(string rootPath)
        {
            this.rootPath = string.IsNullOrWhiteSpace(rootPath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OmenSuperHub", "Lighting")
                : rootPath;
        }

        public string RootDirectory
        {
            get { return rootPath; }
        }

        public string GetProfilePath(LightingDeviceDescriptor device, KeyboardLayout layout)
        {
            string devicePart = Sanitize(device == null ? "Unknown" : device.DeviceType);
            string layoutPart = Sanitize(layout == null ? "Unknown" : layout.LayoutId);
            return Path.Combine(RootDirectory, devicePart + "-" + layoutPart + ".json");
        }

        public LightingProfile CreateDefault(LightingDeviceDescriptor device, KeyboardLayout layout)
        {
            LightingProfile profile = new LightingProfile
            {
                Name = "默认",
                Ownership = OwnershipMode.OnlyLocal,
                SkipLightingRestore = true,
                Device = new LightingDeviceSelector
                {
                    DeviceClass = DeviceClass.Notebook,
                    DeviceType = device == null ? string.Empty : device.DeviceType,
                    SSID = device == null ? "*" : device.SSID,
                    Cycle = device == null ? "*" : device.Cycle,
                    LayoutId = layout == null ? string.Empty : layout.LayoutId
                },
                Keyboard = new KeyboardLightingProfile
                {
                    LayoutId = layout == null ? string.Empty : layout.LayoutId,
                    ActiveControl = layout == null ? KeyboardControlKind.Zone : KeyboardControlKind.PerKey,
                    ZoneProtocol = device == null ? ZoneLightingProtocol.BasicFourZone : device.DefaultZoneProtocol,
                    Brightness = 100,
                    ZoneBrightness = 100,
                    ZoneColors = DefaultZoneColors()
                },
                LightBar = new LightBarLightingProfile
                {
                    Present = device != null && (device.Capabilities & LightingCapabilities.LightBar) != 0,
                    ZoneProtocol = device == null ? ZoneLightingProtocol.BasicFourZone : device.LightBarDefaultZoneProtocol,
                    Brightness = 100,
                    ZoneColors = DefaultZoneColors()
                }
            };
            if (layout != null)
            {
                foreach (string key in layout.UniqueKeyNames())
                    profile.Keyboard.StaticColors[key] = new RgbColor(255, 0, 0);
            }
            return profile;
        }

        public LightingProfileLoadResult LoadOrDefault(string path, LightingDeviceDescriptor device, KeyboardLayout layout)
        {
            LightingProfile fallback = CreateDefault(device, layout);
            if (!File.Exists(path))
                return new LightingProfileLoadResult { Profile = fallback, LoadedFromDisk = false };

            try
            {
                LightingProfile profile = JsonConvert.DeserializeObject<LightingProfile>(File.ReadAllText(path, Encoding.UTF8), serializerSettings);
                Validate(profile, device, layout);
                return new LightingProfileLoadResult { Profile = profile, LoadedFromDisk = true };
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 灯控配置加载失败，已使用默认配置：" + ex.Message);
                return new LightingProfileLoadResult
                {
                    Profile = fallback,
                    LoadedFromDisk = false,
                    Message = "灯控配置无效，未自动覆盖原文件：" + ex.Message
                };
            }
        }

        public LightingResult Save(string path, LightingProfile profile, LightingDeviceDescriptor device, KeyboardLayout layout)
        {
            lock (saveSync)
                return SaveCore(path, profile, device, layout);
        }

        private LightingResult SaveCore(string path, LightingProfile profile, LightingDeviceDescriptor device, KeyboardLayout layout)
        {
            try
            {
                Validate(profile, device, layout);
                string fullPath = Path.GetFullPath(path);
                string directory = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrEmpty(directory))
                    return LightingResult.Fail("配置路径无效。");
                Directory.CreateDirectory(directory);

                string tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                string backupPath = fullPath + ".bak";
                try
                {
                    File.WriteAllText(tempPath, JsonConvert.SerializeObject(profile, serializerSettings), new UTF8Encoding(false));
                    if (File.Exists(fullPath))
                        File.Replace(tempPath, fullPath, backupPath, true);
                    else
                        File.Move(tempPath, fullPath);
                }
                finally
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                return LightingResult.Ok("配置已保存。");
            }
            catch (Exception ex)
            {
                return LightingResult.Fail("配置保存失败：" + ex.Message);
            }
        }

        public LightingProfile Import(string path, LightingDeviceDescriptor device, KeyboardLayout layout)
        {
            LightingProfile profile = JsonConvert.DeserializeObject<LightingProfile>(File.ReadAllText(path, Encoding.UTF8), serializerSettings);
            Validate(profile, device, layout);
            return profile;
        }

        public LightingProfile Clone(LightingProfile profile)
        {
            return JsonConvert.DeserializeObject<LightingProfile>(JsonConvert.SerializeObject(profile, serializerSettings), serializerSettings);
        }

        public void Validate(LightingProfile profile, LightingDeviceDescriptor device, KeyboardLayout layout)
        {
            if (profile == null)
                throw new InvalidOperationException("配置为空。");
            if (profile.SchemaVersion != LightingProfile.CurrentSchemaVersion)
                throw new InvalidOperationException("不支持的配置 SchemaVersion：" + profile.SchemaVersion);
            if (profile.Device == null || profile.Device.DeviceClass != DeviceClass.Notebook)
                throw new InvalidOperationException("配置目标不是笔记本设备。");
            if (device == null || !string.Equals(profile.Device.DeviceType, device.DeviceType, StringComparison.Ordinal))
                throw new InvalidOperationException("配置机型与当前笔记本不匹配。");
            if (device.IsPerKey && profile.Keyboard.ActiveControl == KeyboardControlKind.PerKey && layout == null)
                throw new InvalidOperationException("当前逐键笔记本没有已验证布局。");
            if (layout != null && !string.Equals(profile.Keyboard.LayoutId, layout.LayoutId, StringComparison.Ordinal))
                throw new InvalidOperationException("配置布局与当前键盘语言或 Cycle 不匹配。");
            if (profile.Keyboard.Brightness < 0 || profile.Keyboard.Brightness > 100)
                throw new InvalidOperationException("逐键键盘亮度必须为 0～100。");
            if (profile.Keyboard.ZoneBrightness < 0 || profile.Keyboard.ZoneBrightness > 255)
                throw new InvalidOperationException("BIOS 分区键盘亮度必须为 0～255。");
            if (profile.Keyboard.ZoneProtocol == ZoneLightingProtocol.DojoMcu && profile.Keyboard.ZoneBrightness > 100)
                throw new InvalidOperationException("FourZoneAni MCU 键盘亮度必须为 0～100。");
            if (profile.LightBar.Brightness < 0 || profile.LightBar.Brightness > 255)
                throw new InvalidOperationException("BIOS 灯条亮度必须为 0～255。");
            ValidateZoneColors(profile.Keyboard.ZoneColors, "键盘");
            ValidateZoneColors(profile.LightBar.ZoneColors, "灯条");
            if (profile.Audio.RefreshMs < 100 || profile.Audio.RefreshMs > 1000)
                throw new InvalidOperationException("音频刷新周期必须为 100～1000 ms。");
            if (profile.Audio.Threshold < 0 || profile.Audio.Threshold > 1)
                throw new InvalidOperationException("音频门限必须为 0～1。");
            if (profile.Audio.Gain <= 0 || profile.Audio.Gain > 20)
                throw new InvalidOperationException("音频增益必须大于 0 且不超过 20。");
            LightingEffectValidator.Validate(profile.Keyboard.Animation);

            if (layout != null)
            {
                HashSet<string> validKeys = new HashSet<string>(layout.UniqueKeyNames(), StringComparer.Ordinal);
                string unknown = profile.Keyboard.StaticColors.Keys.FirstOrDefault(k => !validKeys.Contains(k));
                if (unknown != null)
                    throw new InvalidOperationException("配置包含当前布局不存在的键位：" + unknown);
            }
        }

        private static void ValidateZoneColors(IList<RgbColor> colors, string target)
        {
            if (colors == null || colors.Count == 0)
                return;
            if (colors.Count != 4)
                throw new InvalidOperationException(target + "分区颜色必须为 0 个或 4 个。");
        }

        private static List<RgbColor> DefaultZoneColors()
        {
            return new List<RgbColor>
            {
                new RgbColor(255, 0, 0), new RgbColor(0, 255, 0),
                new RgbColor(0, 64, 255), new RgbColor(255, 255, 0)
            };
        }

        private static string Sanitize(string value)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars())
                value = value.Replace(invalid, '_');
            return value;
        }
    }
}
