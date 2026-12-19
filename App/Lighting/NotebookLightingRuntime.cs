using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class NotebookLightingRuntime : IDisposable
    {
        private readonly object sync = new object();
        private readonly LightingProfileStore store;
        private readonly SerialLightingQueue lightingQueue = new SerialLightingQueue();
        private readonly IZoneLightingHardware zoneHardwareOverride;
        private readonly IPerKeyHardware perKeyHardwareOverride;
        private readonly Func<IAudioLightingSink, AudioLightingSettings, IAudioLightingRunner> audioRunnerFactory;
        private PerKeyLightingAdapter adapter;
        private ZoneLightingAdapter zoneAdapter;
        private IAudioLightingRunner audioRunner;
        private ZoneLightingTarget? audioZoneTarget;
        private LightingMode modeBeforeAudio = LightingMode.Static;
        private LightingMode lightBarModeBeforeAudio = LightingMode.Static;
        private bool initialized;
        private bool disposed;
        private bool startupRestoreStarted;
        private bool hasPersistedProfile;
        private bool dynamicPerKeyAttempted;

        public static NotebookLightingRuntime Current { get; } = new NotebookLightingRuntime();

        public NotebookLightingRuntime()
            : this(null, null)
        {
        }

        internal NotebookLightingRuntime(IZoneLightingHardware zoneHardwareOverride)
            : this(zoneHardwareOverride, null)
        {
        }

        internal NotebookLightingRuntime(IZoneLightingHardware zoneHardwareOverride, string profileRoot)
            : this(zoneHardwareOverride, profileRoot, null)
        {
        }

        internal NotebookLightingRuntime(IZoneLightingHardware zoneHardwareOverride, string profileRoot,
            Func<IAudioLightingSink, AudioLightingSettings, IAudioLightingRunner> audioRunnerFactory)
            : this(zoneHardwareOverride, profileRoot, audioRunnerFactory, null)
        {
        }

        internal NotebookLightingRuntime(IZoneLightingHardware zoneHardwareOverride, string profileRoot,
            Func<IAudioLightingSink, AudioLightingSettings, IAudioLightingRunner> audioRunnerFactory,
            IPerKeyHardware perKeyHardwareOverride)
        {
            this.zoneHardwareOverride = zoneHardwareOverride;
            this.perKeyHardwareOverride = perKeyHardwareOverride;
            this.audioRunnerFactory = audioRunnerFactory ??
                ((sink, settings) => new WasapiAudioLightingRunner(sink, settings));
            store = new LightingProfileStore(profileRoot);
        }

        public LightingDeviceDescriptor Device { get; private set; }
        public KeyboardLayout Layout { get; private set; }
        public LightingProfile Profile { get; private set; }
        public string ProfilePath { get; private set; }
        public bool IsSupported { get; private set; }
        public bool IsPerKeySupported { get; private set; }
        public bool IsZoneKeyboardSupported { get; private set; }
        public bool IsLightBarSupported { get; private set; }
        public NotebookKeyboardKind KeyboardKind { get; private set; } = NotebookKeyboardKind.Unknown;
        public int KeyboardZoneCount
        {
            get
            {
                if (KeyboardKind == NotebookKeyboardKind.Normal || KeyboardKind == NotebookKeyboardKind.PerKeyRgb)
                    return 0;
                if (KeyboardKind == NotebookKeyboardKind.OneZone)
                    return 1;
                return IsZoneKeyboardSupported ? 4 : 0;
            }
        }
        public bool SupportsZoneColors { get { return KeyboardZoneCount > 0; } }
        public bool IsGenericSlotLayout { get { return Layout != null && Layout.Validation == ValidationStatus.SlotMapped; } }
        public string UnavailableReason { get; private set; } = "尚未发现受支持的笔记本灯控设备。";
        public string PerKeyUnavailableReason { get; private set; } = "当前笔记本未启用逐键灯控。";
        public bool IsAudioRunning { get { return audioRunner != null && audioRunner.IsRunning; } }
        public event EventHandler LightingUnsetChanged;
        public bool IsLightingUnset { get { return Profile == null || Profile.SkipLightingRestore; } }

        public LightingResult SetLightingUnset(bool value)
        {
            if (!IsSupported)
                return LightingResult.Fail(UnavailableReason);
            bool changed = Profile.SkipLightingRestore != value;
            Profile.SkipLightingRestore = value;
            LightingResult saved = SaveProfile();
            if (saved.Success && changed)
                RaiseLightingUnsetChanged();
            return saved;
        }

        public bool Initialize(string deviceType, string ssid, string cycle)
        {
            return Initialize(deviceType, ssid, cycle, false, false, true);
        }

        public bool Initialize(string deviceType, string ssid, string cycle,
            bool enableZoneKeyboard, bool enableLightBar, bool enablePerKey, int keyboardType = -1)
        {
            lock (sync)
            {
                if (initialized)
                    return IsSupported;
                initialized = true;
                try
                {
                    Device = NotebookLightingCatalog.Resolve(deviceType, ssid, cycle);
                    if (Device == null && enablePerKey)
                    {
                        Device = new LightingDeviceDescriptor
                        {
                            DeviceType = string.IsNullOrWhiteSpace(deviceType) ? "UnknownNotebook" : deviceType,
                            DeviceClass = DeviceClass.Notebook,
                            SSID = string.IsNullOrWhiteSpace(ssid) ? "*" : ssid,
                            Cycle = string.IsNullOrWhiteSpace(cycle) ? "*" : cycle,
                            Product = "OMEN Notebook",
                            Transport = LightingTransportKind.McuHid,
                            Capabilities = LightingCapabilities.Static | LightingCapabilities.Animation | LightingCapabilities.Audio |
                                LightingCapabilities.PerKey | LightingCapabilities.Flash | LightingCapabilities.Brightness,
                            Validation = ValidationStatus.Unknown,
                            ValidationNote = "BIOS 报告 RgbPerKey；HID 与 MCU DeviceInfo 只用于验证键盘，缺少槽位映射时保持只读。"
                        };
                    }
                    else if (Device == null && enableZoneKeyboard)
                    {
                        // BIOS 已报告键盘背光能力时，保留旧机型 BasicFourZone 的只读识别与迁移路径；
                        // 此回退只开放 WMI 分区协议，绝不据此猜测逐键 MCU 端点。
                        Device = new LightingDeviceDescriptor
                        {
                            DeviceType = string.IsNullOrWhiteSpace(deviceType) ? "UnknownNotebook" : deviceType,
                            DeviceClass = DeviceClass.Notebook,
                            SSID = string.IsNullOrWhiteSpace(ssid) ? "*" : ssid,
                            Cycle = string.IsNullOrWhiteSpace(cycle) ? "*" : cycle,
                            Product = "OMEN Notebook",
                            Transport = LightingTransportKind.BiosWmi,
                            Capabilities = LightingCapabilities.FourZone | LightingCapabilities.Brightness,
                            Validation = ValidationStatus.Unknown,
                            ValidationNote = "机型不在逐键目录中；仅使用 BIOS 已报告的键盘背光能力。"
                        };
                    }
                    if (Device == null || Device.DeviceClass != DeviceClass.Notebook)
                    {
                        UnavailableReason = "当前设备不属于已验证的笔记本灯控范围。";
                        return false;
                    }

                    KeyboardKind = MapKeyboardKind(keyboardType, Device, enablePerKey);
                    bool pendingPerKey = false;
                    if (enablePerKey)
                    {
                        if (!Device.IsPerKey)
                        {
                            PerKeyUnavailableReason = "当前设备不属于笔记本逐键灯控范围。";
                        }
                        else
                        {
                            Layout = KeyboardLayoutCatalog.Resolve(deviceType, cycle, 0);
                            if (Layout == null || !Layout.IsWritable)
                            {
                                pendingPerKey = true;
                                PerKeyUnavailableReason = "正在验证键盘 MCU 端点与槽位映射。";
                            }
                            else
                                IsPerKeySupported = true;
                        }
                    }

                    IsZoneKeyboardSupported = enableZoneKeyboard && KeyboardKind != NotebookKeyboardKind.PerKeyRgb;
                    IsLightBarSupported = enableLightBar;
                    if (!IsPerKeySupported && !pendingPerKey && !IsZoneKeyboardSupported && !IsLightBarSupported)
                    {
                        UnavailableReason = enablePerKey ? PerKeyUnavailableReason : "当前笔记本没有可用的键盘或灯条控制路径。";
                        return false;
                    }

                    ProfilePath = store.GetProfilePath(Device, Layout);
                    LightingProfileLoadResult load = store.LoadOrDefault(ProfilePath, Device, Layout);
                    Profile = load.Profile;
                    hasPersistedProfile = load.LoadedFromDisk;
                    if (!string.IsNullOrEmpty(load.Message))
                        Logger.Info("[WARN] " + load.Message);
                    NormalizeProfile();

                    if (IsPerKeySupported)
                        adapter = new PerKeyLightingAdapter(perKeyHardwareOverride ?? new McuPerKeyHardware(Device.PerKeyEndpoints), Layout, lightingQueue);
                    if (IsZoneKeyboardSupported || IsLightBarSupported)
                    {
                        IZoneLightingHardware zoneHardware = zoneHardwareOverride ?? (IZoneLightingHardware)new WmiZoneLightingHardware();
                        if (zoneHardwareOverride == null && Device.DefaultZoneProtocol == ZoneLightingProtocol.DojoMcu && Device.PerKeyEndpoints.Count > 0)
                            zoneHardware = new CompositeZoneLightingHardware(zoneHardware, new McuZoneLightingHardware(Device.PerKeyEndpoints), true);
                        zoneAdapter = new ZoneLightingAdapter(zoneHardware, lightingQueue);
                    }

                    SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
                    IsSupported = true;
                    UnavailableReason = string.Empty;
                    return true;
                }
                catch (Exception ex)
                {
                    UnavailableReason = "灯控运行时初始化失败：" + ex.Message;
                    Logger.Error(UnavailableReason);
                    return false;
                }
            }
        }

        public async Task<LightingResult> InitializeKeyboardLanguageAsync()
        {
            PerKeyLightingAdapter current;
            lock (sync)
            {
                current = adapter;
                if (!initialized || !IsPerKeySupported || current == null || Device == null || !Device.SupportsKeyboardLanguage)
                    return LightingResult.Ok("当前键盘无需语言布局初始化。");
            }

            try
            {
                int language = await current.GetKeyboardLanguageAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
                KeyboardLayout localized = KeyboardLayoutCatalog.Resolve(Device.DeviceType, Device.Cycle, language);
                if (localized == null || !localized.IsWritable)
                    return LightingResult.Fail("MCU 键盘语言没有对应的已验证布局。");
                if (Layout != null && string.Equals(Layout.LayoutId, localized.LayoutId, StringComparison.Ordinal))
                    return LightingResult.Ok("键盘布局已与 MCU 语言一致。");

                string path = store.GetProfilePath(Device, localized);
                LightingProfileLoadResult load = store.LoadOrDefault(path, Device, localized);
                lock (sync)
                {
                    if (!ReferenceEquals(adapter, current))
                        return LightingResult.Cancel("灯控适配器已更新，取消语言布局切换。");
                    current.ChangeLayout(localized);
                    Layout = localized;
                    ProfilePath = path;
                    Profile = load.Profile;
                    hasPersistedProfile = load.LoadedFromDisk;
                    NormalizeProfile();
                }
                Logger.Info("已按 MCU 键盘语言选择布局：" + localized.LayoutId);
                return LightingResult.Ok("已按 MCU 键盘语言选择 " + localized.Language + " 布局。");
            }
            catch (Exception ex)
            {
                // 读取失败时保留 Global，与 OCC 的回退行为一致，不影响基础逐键控制。
                Logger.Info("[WARN] 键盘语言布局初始化失败，保留 Global：" + ex.Message);
                return LightingResult.Fail("键盘语言读取失败，已保留 Global 布局：" + ex.Message);
            }
        }

        public async Task<LightingResult> InitializeDynamicPerKeyAsync(bool retry = false)
        {
            if (retry)
                dynamicPerKeyAttempted = false;
            if (!initialized || Device == null || !Device.IsPerKey || IsPerKeySupported || dynamicPerKeyAttempted)
                return LightingResult.Ok("无需初始化通用逐键布局。");
            dynamicPerKeyAttempted = true;
            try
            {
                List<PerKeyEndpoint> endpoints = await Task.Run(() => NotebookHidEndpointValidator.DiscoverNotebookEndpoints(Device.DeviceType)).ConfigureAwait(false);
                if (endpoints.Count == 0)
                    throw new InvalidOperationException("没有枚举到候选键盘 MCU HID 端点。");
                var hardware = new McuPerKeyHardware(endpoints);
                int slotCount = await hardware.GetSlotCountAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
                KeyboardLayout slotLayout = KeyboardLayoutCatalog.CreateSlotLayout(Device.DeviceType, slotCount);
                string path = store.GetProfilePath(Device, slotLayout);
                LightingProfileLoadResult load = store.LoadOrDefault(path, Device, slotLayout);
                lock (sync)
                {
                    Layout = slotLayout;
                    ProfilePath = path;
                    Profile = load.Profile;
                    hasPersistedProfile = load.LoadedFromDisk;
                    IsPerKeySupported = true;
                    KeyboardKind = NotebookKeyboardKind.PerKeyRgb;
                    adapter = new PerKeyLightingAdapter(hardware, slotLayout, lightingQueue);
                    PerKeyUnavailableReason = string.Empty;
                    NormalizeProfile();
                }
                return LightingResult.Ok("已根据已验证槽位映射创建 " + slotCount + " 槽位通用逐键布局。");
            }
            catch (Exception ex)
            {
                PerKeyUnavailableReason = "通用逐键适配失败：" + ex.Message;
                Logger.Info("[WARN] " + PerKeyUnavailableReason);
                return LightingResult.Fail(PerKeyUnavailableReason);
            }
        }

        private static NotebookKeyboardKind MapKeyboardKind(int keyboardType, LightingDeviceDescriptor device, bool enablePerKey)
        {
            switch (keyboardType)
            {
                case 0: return NotebookKeyboardKind.Normal;
                case 1:
                case 2:
                case 6: // FourZoneMCUWithNumpad
                case 7: return NotebookKeyboardKind.FourZone; // FourZoneMCUWithoutNumpad
                case 3: return NotebookKeyboardKind.PerKeyRgb;
                case 4:
                case 5: return NotebookKeyboardKind.OneZone;
                default:
                    return enablePerKey && device.IsPerKey ? NotebookKeyboardKind.PerKeyRgb : NotebookKeyboardKind.Unknown;
            }
        }

        internal void NormalizeProfile()
        {
            Profile.Keyboard.ZoneColors = NormalizeZoneColors(Profile.Keyboard.ZoneColors);
            Profile.LightBar.ZoneColors = NormalizeZoneColors(Profile.LightBar.ZoneColors);
            Profile.LightBar.Present = IsLightBarSupported;
            Profile.Ownership = OwnershipMode.OnlyLocal;
            ZoneLightingProtocol automaticProtocol = Device.DefaultZoneProtocol;
            Profile.Keyboard.ZoneProtocol = automaticProtocol;
            Profile.LightBar.ZoneProtocol = Device.LightBarDefaultZoneProtocol;
            bool normalBacklight = KeyboardKind == NotebookKeyboardKind.Normal;
            if (!normalBacklight)
            {
                if (Profile.Keyboard.ZoneBrightness > 100) Profile.Keyboard.ZoneBrightness = 100;
                if (Profile.LightBar.Brightness > 100) Profile.LightBar.Brightness = 100;
            }
            if (!IsPerKeySupported)
                Profile.Keyboard.ActiveControl = KeyboardControlKind.Zone;
            if (Profile.Keyboard.Animation == null)
                Profile.Keyboard.Animation = new LightingEffectProfile();
            if (Profile.LightBar.Animation == null)
                Profile.LightBar.Animation = new LightingEffectProfile();
            if (IsPerKeySupported && Device != null &&
                !McuLightingEffects.SupportsPerKeyEffect(Device.DeviceType, Profile.Keyboard.Animation.Effect))
            {
                Profile.Keyboard.Animation.Effect = McuLightingEffects.GetPerKeyAnimationEffects(Device.DeviceType)[0];
                Profile.Keyboard.Animation.Scheme = 0;
            }
        }

        public LightingProfile CloneProfile()
        {
            return Profile == null ? null : store.Clone(Profile);
        }

        public Task<LightingResult> RestoreOnStartupAsync()
        {
            if (!IsSupported || startupRestoreStarted || !hasPersistedProfile || Profile.SkipLightingRestore ||
                Profile.Startup.Policy != StartupPolicy.Restore || !Profile.Startup.AutoRestore)
                return Task.FromResult(LightingResult.Ok("启动恢复未启用。"));
            startupRestoreStarted = true;
            return ApplyProfileAsync();
        }

        public async Task<LightingResult> ApplyStaticColorsAsync(IDictionary<string, RgbColor> colors,
            int brightness, bool saveToFlash, bool persist = true)
        {
            LightingResult access = EnsurePerKeyWritable();
            if (!access.Success)
                return access;
            await StopAudioRunnerAsync().ConfigureAwait(false);
            Profile.Keyboard.ActiveControl = KeyboardControlKind.PerKey;
            Profile.Keyboard.Mode = LightingMode.Static;
            Profile.Keyboard.Brightness = brightness;
            Profile.Keyboard.SaveStaticToFlash = saveToFlash;
            Profile.Keyboard.StaticColors = new Dictionary<string, RgbColor>(colors, StringComparer.Ordinal);
            LightingResult result = await adapter.ApplyStaticAsync(Profile.Keyboard.StaticColors, brightness, saveToFlash).ConfigureAwait(false);
            return await SaveAfterApply(result, persist).ConfigureAwait(false);
        }

        public async Task<LightingResult> ApplyStaticPresetAsync(RgbColor color)
        {
            if (!IsPerKeySupported)
                return LightingResult.Fail(PerKeyUnavailableReason);
            Dictionary<string, RgbColor> colors = CloneProfile().Keyboard.StaticColors;
            foreach (string key in Layout.UniqueKeyNames())
                colors[key] = color;
            return await ApplyStaticColorsAsync(colors, Profile.Keyboard.Brightness, false).ConfigureAwait(false);
        }

        public async Task<LightingResult> ApplyAnimationAsync(LightingEffectProfile effect)
        {
            LightingResult access = EnsurePerKeyWritable();
            if (!access.Success)
                return access;
            if (effect == null || Device == null ||
                !McuLightingEffects.SupportsPerKeyEffect(Device.DeviceType, effect.Effect))
                return LightingResult.Fail("当前逐键机型不支持该动画效果，未向硬件发送命令。");
            await StopAudioRunnerAsync().ConfigureAwait(false);
            Profile.Keyboard.ActiveControl = KeyboardControlKind.PerKey;
            Profile.Keyboard.Mode = LightingMode.Animation;
            Profile.Keyboard.Animation = CloneEffect(effect);
            LightingResult result = await adapter.ApplyAnimationAsync(Profile.Keyboard.Animation, Profile.Keyboard.Brightness).ConfigureAwait(false);
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public async Task<LightingResult> SetBrightnessAsync(int brightness)
        {
            LightingResult access = EnsurePerKeyWritable();
            if (!access.Success)
                return access;
            if (brightness < 0 || brightness > 100)
                return LightingResult.Fail("逐键键盘亮度必须为 0～100。");
            Profile.Keyboard.ActiveControl = KeyboardControlKind.PerKey;
            Profile.Keyboard.Brightness = brightness;
            if (brightness == 0)
                return await SetOffAsync().ConfigureAwait(false);

            LightingResult result;
            if (Profile.Keyboard.Mode == LightingMode.Off)
            {
                // 从关闭状态调亮时，点击与重启都恢复同一份静态颜色，避免只点亮当前硬件残留灯效。
                Profile.Keyboard.Mode = LightingMode.Static;
                result = await ApplyPerKeyProfileAsync().ConfigureAwait(false);
            }
            else
            {
                result = await adapter.SetBrightnessAsync(brightness).ConfigureAwait(false);
            }
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public async Task<LightingResult> SetOffAsync()
        {
            LightingResult access = EnsurePerKeyWritable();
            if (!access.Success)
                return access;
            await StopAudioRunnerAsync().ConfigureAwait(false);
            Profile.Keyboard.ActiveControl = KeyboardControlKind.PerKey;
            Profile.Keyboard.Mode = LightingMode.Off;
            LightingResult result = await adapter.SetOffAsync().ConfigureAwait(false);
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public ZoneLightingProtocol GetZoneProtocol(ZoneLightingTarget target)
        {
            return target == ZoneLightingTarget.LightBar ? Profile.LightBar.ZoneProtocol : Profile.Keyboard.ZoneProtocol;
        }

        public int GetZoneBrightness(ZoneLightingTarget target)
        {
            return target == ZoneLightingTarget.LightBar ? Profile.LightBar.Brightness : Profile.Keyboard.ZoneBrightness;
        }

        public static bool ShouldCheckNormalBacklightOption(bool lightingUnset, int savedBrightness, int optionValue)
        {
            return !lightingUnset && savedBrightness == optionValue && (optionValue == 100 || optionValue == 228);
        }

        public static string FormatNormalBacklightStatus(int rawValue)
        {
            string state = rawValue == 100 ? Strings.LightingOff :
                rawValue == 228 ? Strings.LightingOn :
                rawValue < 0 ? Strings.LightingStatusUnknown : Strings.LightingOn + " (" + rawValue + ")";
            return Strings.LightingBacklightStatus + ": " + state;
        }

        public List<RgbColor> GetZoneColors(ZoneLightingTarget target)
        {
            return NormalizeZoneColors(target == ZoneLightingTarget.LightBar ? Profile.LightBar.ZoneColors : Profile.Keyboard.ZoneColors);
        }

        public LightingEffectProfile GetZoneAnimation(ZoneLightingTarget target)
        {
            return CloneEffect(target == ZoneLightingTarget.LightBar ? Profile.LightBar.Animation : Profile.Keyboard.Animation);
        }

        public async Task<LightingResult> ApplyZoneStaticAsync(ZoneLightingTarget target, IList<RgbColor> colors, bool persist = true)
        {
            LightingResult access = EnsureZoneWritable(target);
            if (!access.Success)
                return access;
            if (audioZoneTarget == target)
                await StopAudioRunnerAsync().ConfigureAwait(false);
            RgbColor[] snapshot = NormalizeZoneColors(colors).ToArray();
            if (target == ZoneLightingTarget.Keyboard && KeyboardZoneCount == 1)
                snapshot = Enumerable.Repeat(snapshot[0], 4).ToArray();
            SetZoneColors(target, snapshot.ToList());
            SetZoneMode(target, LightingMode.Static);
            LightingResult result = await zoneAdapter.ApplyStaticAsync(target, GetZoneProtocol(target), snapshot,
                GetZoneBrightness(target)).ConfigureAwait(false);
            return await SaveAfterApply(result, persist).ConfigureAwait(false);
        }

        public async Task<LightingResult> ApplyZoneAnimationAsync(ZoneLightingTarget target, LightingEffectProfile effect)
        {
            LightingResult access = EnsureZoneWritable(target);
            if (!access.Success)
                return access;
            ZoneLightingProtocol protocol = GetZoneProtocol(target);
            if (IsZoneAudioPulse(protocol, effect))
                return await StartZoneAudioAsync(target, effect).ConfigureAwait(false);
            if (audioZoneTarget == target)
                await StopAudioRunnerAsync().ConfigureAwait(false);
            LightingEffectProfile snapshot = CloneEffect(effect);
            if (snapshot.Themes == 4 || protocol == ZoneLightingProtocol.BasicFourZone)
                snapshot.Colors = GetZoneColors(target);
            SetZoneAnimation(target, snapshot);
            SetZoneMode(target, LightingMode.Animation);
            LightingResult result = await zoneAdapter.ApplyAnimationAsync(target, protocol, snapshot,
                GetZoneBrightness(target)).ConfigureAwait(false);
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public async Task<LightingResult> SetZoneBrightnessAsync(ZoneLightingTarget target, int brightness)
        {
            LightingResult access = EnsureZoneWritable(target);
            if (!access.Success)
                return access;
            if (audioZoneTarget == target)
                await StopAudioRunnerAsync().ConfigureAwait(false);
            bool normalBacklight = target == ZoneLightingTarget.Keyboard && KeyboardKind == NotebookKeyboardKind.Normal;
            if (brightness < 0 || brightness > (normalBacklight ? 255 : 100))
                return LightingResult.Fail(normalBacklight ? "普通背光命令值必须在 0~255 之间。" : "分区键盘与灯条亮度必须在 0~100 之间。");
            if (target == ZoneLightingTarget.LightBar)
            {
                Profile.LightBar.Brightness = brightness;
                Profile.LightBar.Enabled = true;
            }
            else
            {
                Profile.Keyboard.ZoneBrightness = brightness;
                Profile.Keyboard.ActiveControl = KeyboardControlKind.Zone;
            }

            LightingResult result;
            if (!normalBacklight && brightness == 0)
            {
                SetZoneMode(target, LightingMode.Off);
                result = await zoneAdapter.SetOffAsync(target, GetZoneProtocol(target)).ConfigureAwait(false);
            }
            else if (!normalBacklight &&
                (target == ZoneLightingTarget.LightBar ? Profile.LightBar.Mode : Profile.Keyboard.Mode) == LightingMode.Off)
            {
                // 从关闭状态调亮时，立即应用并在重启后恢复同一份静态灯效。
                SetZoneMode(target, LightingMode.Static);
                result = await ApplyZoneProfileAsync(target).ConfigureAwait(false);
            }
            else
            {
                result = await zoneAdapter.SetBrightnessAsync(target, GetZoneProtocol(target), brightness).ConfigureAwait(false);
            }
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public async Task<LightingResult> SetZoneOffAsync(ZoneLightingTarget target)
        {
            LightingResult access = EnsureZoneWritable(target);
            if (!access.Success)
                return access;
            if (audioZoneTarget == target)
                await StopAudioRunnerAsync().ConfigureAwait(false);
            SetZoneMode(target, LightingMode.Off);
            LightingResult result = await zoneAdapter.SetOffAsync(target, GetZoneProtocol(target)).ConfigureAwait(false);
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public async Task<ZoneLightingState> RefreshZoneKeyboardStateAsync()
        {
            if (!IsZoneKeyboardSupported || zoneAdapter == null)
                return null;
            ZoneLightingStateResult refreshed = await zoneAdapter.ReadKeyboardStateAsync(GetZoneProtocol(ZoneLightingTarget.Keyboard)).ConfigureAwait(false);
            if (refreshed.Result == null || !refreshed.Result.Success || refreshed.State == null)
            {
                if (refreshed.Result != null)
                    Logger.Info("[WARN] " + refreshed.Result.Message);
                return null;
            }
            // 硬件状态只用于状态显示。保存的 Profile 是启动恢复与用户选项的唯一来源，
            // 不能被 BIOS/HID 当前值覆盖，否则下一次应用会把混合状态重新保存。
            return refreshed.State;
        }

        public async Task<LightingResult> StartAudioAsync()
        {
            LightingResult access = EnsurePerKeyWritable();
            if (!access.Success)
                return access;
            if ((Device.Capabilities & LightingCapabilities.Audio) == 0)
                return LightingResult.Fail("当前笔记本未声明音频灯效能力。");
            await StopAudioRunnerAsync().ConfigureAwait(false);
            if (Profile.Keyboard.Mode != LightingMode.Audio)
                modeBeforeAudio = Profile.Keyboard.Mode;
            Profile.Keyboard.ActiveControl = KeyboardControlKind.PerKey;
            audioRunner = audioRunnerFactory(adapter, Profile.Audio);
            LightingResult result = await audioRunner.StartAsync().ConfigureAwait(false);
            if (result.Success)
                Profile.Keyboard.Mode = LightingMode.Audio;
            else
            {
                await StopAudioRunnerAsync().ConfigureAwait(false);
                return result;
            }
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public async Task<LightingResult> StartZoneAudioAsync(ZoneLightingTarget target, LightingEffectProfile effect)
        {
            LightingResult access = EnsureZoneWritable(target);
            if (!access.Success)
                return access;
            ZoneLightingProtocol protocol = GetZoneProtocol(target);
            LightingEffectProfile snapshot = CloneEffect(effect);
            if (!IsZoneAudioPulse(protocol, snapshot))
                return LightingResult.Fail("当前分区协议不支持该 Audio Pulse 灯效。");

            await StopAudioRunnerAsync().ConfigureAwait(false);
            snapshot.Themes = 4;
            snapshot.Colors = (snapshot.Colors == null || snapshot.Colors.Count < 2
                    ? GetZoneColors(target) : snapshot.Colors)
                .Take(2).ToList();
            if (snapshot.Colors.Count < 2)
                return LightingResult.Fail("Audio Pulse 需要低频和高频两种颜色。");

            if (target == ZoneLightingTarget.LightBar)
            {
                if (Profile.LightBar.Mode != LightingMode.Audio)
                    lightBarModeBeforeAudio = Profile.LightBar.Mode;
            }
            else if (Profile.Keyboard.Mode != LightingMode.Audio)
            {
                modeBeforeAudio = Profile.Keyboard.Mode;
            }

            Profile.Audio.Colors = new List<RgbColor>(snapshot.Colors);
            var sink = new ZoneAudioLightingSink(zoneAdapter, target, protocol, snapshot, GetZoneBrightness(target));
            audioZoneTarget = target;
            audioRunner = audioRunnerFactory(sink, Profile.Audio);
            LightingResult result = await audioRunner.StartAsync().ConfigureAwait(false);
            if (!result.Success)
            {
                await StopAudioRunnerAsync().ConfigureAwait(false);
                return result;
            }
            SetZoneAnimation(target, snapshot);
            SetZoneMode(target, LightingMode.Audio);
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        private static bool IsZoneAudioPulse(ZoneLightingProtocol protocol, LightingEffectProfile effect)
        {
            return effect != null && ((protocol == ZoneLightingProtocol.Dojo && effect.Effect == 8) ||
                (protocol == ZoneLightingProtocol.DojoMcu && effect.Effect == McuLightingEffects.AudioPulse));
        }

        public async Task<LightingResult> StopAudioAsync()
        {
            ZoneLightingTarget? zoneTarget = audioZoneTarget;
            await StopAudioRunnerAsync().ConfigureAwait(false);
            LightingResult result;
            if (zoneTarget == ZoneLightingTarget.LightBar)
            {
                Profile.LightBar.Mode = lightBarModeBeforeAudio == LightingMode.Audio ? LightingMode.Static : lightBarModeBeforeAudio;
                if (IsZoneAudioPulse(GetZoneProtocol(zoneTarget.Value), Profile.LightBar.Animation))
                    Profile.LightBar.Mode = LightingMode.Static;
                result = await ApplyZoneProfileAsync(zoneTarget.Value).ConfigureAwait(false);
            }
            else if (zoneTarget == ZoneLightingTarget.Keyboard)
            {
                Profile.Keyboard.Mode = modeBeforeAudio == LightingMode.Audio ? LightingMode.Static : modeBeforeAudio;
                if (IsZoneAudioPulse(GetZoneProtocol(zoneTarget.Value), Profile.Keyboard.Animation))
                    Profile.Keyboard.Mode = LightingMode.Static;
                result = await ApplyZoneProfileAsync(zoneTarget.Value).ConfigureAwait(false);
            }
            else
            {
                Profile.Keyboard.Mode = modeBeforeAudio == LightingMode.Audio ? LightingMode.Static : modeBeforeAudio;
                result = await ApplyProfileAsync().ConfigureAwait(false);
            }
            if (!result.Success)
                return result;
            return await SaveAfterApply(result, true).ConfigureAwait(false);
        }

        public async Task<LightingResult> ApplyProfileAsync()
        {
            if (!IsSupported)
                return LightingResult.Fail(UnavailableReason);
            LightingResult access = EnsureWritable();
            if (!access.Success)
                return access;

            LightingResult keyboardResult = LightingResult.Ok("键盘无需恢复。");
            if (IsZoneKeyboardSupported && (!IsPerKeySupported || Profile.Keyboard.ActiveControl == KeyboardControlKind.Zone))
                keyboardResult = await ApplyZoneProfileAsync(ZoneLightingTarget.Keyboard).ConfigureAwait(false);
            else if (IsPerKeySupported)
                keyboardResult = await ApplyPerKeyProfileAsync().ConfigureAwait(false);
            if (!keyboardResult.Success)
                return keyboardResult;

            if (IsLightBarSupported && Profile.LightBar.Enabled)
                return await ApplyZoneProfileAsync(ZoneLightingTarget.LightBar).ConfigureAwait(false);
            return keyboardResult;
        }

        private Task<LightingResult> ApplyPerKeyProfileAsync()
        {
            switch (Profile.Keyboard.Mode)
            {
                case LightingMode.Static:
                    return adapter.ApplyStaticAsync(Profile.Keyboard.StaticColors, Profile.Keyboard.Brightness,
                        Profile.Keyboard.SaveStaticToFlash);
                case LightingMode.Animation:
                    return adapter.ApplyAnimationAsync(Profile.Keyboard.Animation, Profile.Keyboard.Brightness);
                case LightingMode.Audio:
                    return StartAudioAsync();
                case LightingMode.Off:
                    return adapter.SetOffAsync();
                default:
                    return Task.FromResult(LightingResult.Fail("未知逐键灯效模式。"));
            }
        }

        private async Task<LightingResult> ApplyZoneProfileAsync(ZoneLightingTarget target)
        {
            ZoneLightingProtocol protocol = GetZoneProtocol(target);
            // 普通白色背光只有原始开/关命令。手动操作使用 SetBrightness；
            // 恢复也必须走同一路径，不能误发 Basic 四区颜色表（该路径不会设置背光开关）。
            if (target == ZoneLightingTarget.Keyboard && KeyboardKind == NotebookKeyboardKind.Normal)
            {
                if (audioZoneTarget == target)
                    await StopAudioRunnerAsync().ConfigureAwait(false);
                return await zoneAdapter.SetBrightnessAsync(target, protocol, GetZoneBrightness(target)).ConfigureAwait(false);
            }

            LightingMode mode = target == ZoneLightingTarget.LightBar ? Profile.LightBar.Mode : Profile.Keyboard.Mode;
            switch (mode)
            {
                case LightingMode.Static:
                    if (audioZoneTarget == target)
                        await StopAudioRunnerAsync().ConfigureAwait(false);
                    return await zoneAdapter.ApplyStaticAsync(target, protocol, GetZoneColors(target), GetZoneBrightness(target)).ConfigureAwait(false);
                case LightingMode.Animation:
                    LightingEffectProfile animation = GetZoneAnimation(target);
                    if (IsZoneAudioPulse(protocol, animation))
                        return await StartZoneAudioAsync(target, animation).ConfigureAwait(false);
                    if (audioZoneTarget == target)
                        await StopAudioRunnerAsync().ConfigureAwait(false);
                    return await zoneAdapter.ApplyAnimationAsync(target, protocol, animation, GetZoneBrightness(target)).ConfigureAwait(false);
                case LightingMode.Audio:
                    return await StartZoneAudioAsync(target, GetZoneAnimation(target)).ConfigureAwait(false);
                case LightingMode.Off:
                    if (audioZoneTarget == target)
                        await StopAudioRunnerAsync().ConfigureAwait(false);
                    return await zoneAdapter.SetOffAsync(target, protocol).ConfigureAwait(false);
                default:
                    return LightingResult.Fail("未知分区灯效模式。");
            }
        }

        public LightingResult SaveProfile()
        {
            if (!IsSupported)
                return LightingResult.Fail(UnavailableReason);
            LightingResult result = store.Save(ProfilePath, Profile, Device, Layout);
            if (result.Success)
                hasPersistedProfile = true;
            return result;
        }

        public LightingResult ExportProfile(string path)
        {
            return store.Save(path, Profile, Device, Layout);
        }

        public async Task<LightingResult> ImportProfileAsync(string path)
        {
            try
            {
                LightingProfile imported = store.Import(path, Device, Layout);
                await StopAudioRunnerAsync().ConfigureAwait(false);
                Profile = imported;
                NormalizeProfile();
                LightingResult applied = await ApplyProfileAsync().ConfigureAwait(false);
                if (!applied.Success)
                    return applied;
                Profile.SkipLightingRestore = false;
                LightingResult saved = SaveProfile();
                if (saved.Success)
                    RaiseLightingUnsetChanged();
                return saved;
            }
            catch (Exception ex)
            {
                return LightingResult.Fail("配置导入失败：" + ex.Message);
            }
        }

        private LightingResult EnsureWritable()
        {
            if (!IsSupported)
                return LightingResult.Fail(UnavailableReason);
            return LightingResult.Ok("允许写入。");
        }

        private LightingResult EnsurePerKeyWritable()
        {
            if (!IsPerKeySupported || adapter == null)
                return LightingResult.Fail(PerKeyUnavailableReason);
            return EnsureWritable();
        }

        private LightingResult EnsureZoneWritable(ZoneLightingTarget target)
        {
            if (zoneAdapter == null || (target == ZoneLightingTarget.LightBar ? !IsLightBarSupported : !IsZoneKeyboardSupported))
                return LightingResult.Fail(target == ZoneLightingTarget.LightBar ? "当前笔记本未启用灯条控制。" : "当前笔记本未启用分区键盘控制。");
            return EnsureWritable();
        }

        private Task<LightingResult> SaveAfterApply(LightingResult result, bool persist, bool configureLighting = true)
        {
            bool changed = result.Success && configureLighting && Profile.SkipLightingRestore;
            if (changed)
                Profile.SkipLightingRestore = false;
            if (!persist)
            {
                if (changed)
                    RaiseLightingUnsetChanged();
                return Task.FromResult(result);
            }
            LightingResult saved = SaveProfile();
            if (saved.Success && changed)
                RaiseLightingUnsetChanged();
            return Task.FromResult(result.Success ? saved : result);
        }

        private void RaiseLightingUnsetChanged()
        {
            EventHandler handler = LightingUnsetChanged;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        private void SetZoneMode(ZoneLightingTarget target, LightingMode mode)
        {
            if (target == ZoneLightingTarget.LightBar)
            {
                Profile.LightBar.Mode = mode;
                Profile.LightBar.Enabled = true;
            }
            else
            {
                Profile.Keyboard.Mode = mode;
                Profile.Keyboard.ActiveControl = KeyboardControlKind.Zone;
            }
        }

        private void SetZoneColors(ZoneLightingTarget target, List<RgbColor> colors)
        {
            if (target == ZoneLightingTarget.LightBar)
                Profile.LightBar.ZoneColors = colors;
            else
                Profile.Keyboard.ZoneColors = colors;
        }

        private void SetZoneAnimation(ZoneLightingTarget target, LightingEffectProfile effect)
        {
            if (target == ZoneLightingTarget.LightBar)
                Profile.LightBar.Animation = effect;
            else
                Profile.Keyboard.Animation = effect;
        }

        private static List<RgbColor> NormalizeZoneColors(IList<RgbColor> colors)
        {
            if (colors != null && colors.Count == 4)
                return new List<RgbColor>(colors);
            return new List<RgbColor>
            {
                new RgbColor(255, 0, 0), new RgbColor(0, 255, 0),
                new RgbColor(0, 64, 255), new RgbColor(255, 255, 0)
            };
        }

        private async Task StopAudioRunnerAsync()
        {
            IAudioLightingRunner runner = audioRunner;
            audioRunner = null;
            audioZoneTarget = null;
            if (runner == null)
                return;
            await runner.StopAsync().ConfigureAwait(false);
            runner.Dispose();
        }

        private void SystemEvents_PowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume || !IsSupported || !hasPersistedProfile || Profile.SkipLightingRestore ||
                !Profile.Startup.AutoRestore)
                return;
            Task.Run(async () =>
            {
                try
                {
                    LightingResult result = await ApplyProfileAsync().ConfigureAwait(false);
                    if (!result.Success)
                        Logger.Info("[WARN] 休眠恢复灯效失败：" + result.Message);
                }
                catch (Exception ex)
                {
                    Logger.Info("[WARN] 休眠恢复灯效异常：" + ex.Message);
                }
            });
        }

        private static LightingEffectProfile CloneEffect(LightingEffectProfile effect)
        {
            if (effect == null)
                return new LightingEffectProfile();
            return new LightingEffectProfile
            {
                Effect = effect.Effect,
                Scheme = effect.Scheme,
                Themes = effect.Themes,
                Speed = effect.Speed,
                Direction = effect.Direction,
                Size = effect.Size,
                SaveToFlash = effect.SaveToFlash,
                Colors = new List<RgbColor>(effect.Colors ?? new List<RgbColor>())
            };
        }

        public static void ShutdownCurrent()
        {
            Current.Dispose();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
                Task stop = StopAudioRunnerAsync();
                Task.WhenAny(stop, Task.Delay(1500)).GetAwaiter().GetResult();
                if (adapter != null)
                {
                    Task release = adapter.ReleaseAsync();
                    Task.WhenAny(release, Task.Delay(1500)).GetAwaiter().GetResult();
                    adapter.Dispose();
                }
                if (zoneAdapter != null)
                    zoneAdapter.Dispose();
                lightingQueue.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 退出时释放灯控运行时失败：" + ex.Message);
            }
        }
    }
}
