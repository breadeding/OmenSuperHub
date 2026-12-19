using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hp.Bridge.Client.SDKs.McuSDK2;
using Hp.Bridge.Client.SDKs.McuSDK2.Common.DataStructure;
using Hp.Bridge.Client.SDKs.McuSDK2.General.Enums.Lighting;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class ZoneLightingState
    {
        public int Brightness { get; set; } = -1;
        public int AnimationEffect { get; set; } = -1;
        public List<RgbColor> ZoneColors { get; set; } = new List<RgbColor>();
    }

    internal sealed class ZoneLightingStateResult
    {
        public ZoneLightingState State { get; set; }
        public LightingResult Result { get; set; }
    }

    internal interface IZoneLightingHardware
    {
        ZoneLightingState ReadKeyboardState(ZoneLightingProtocol protocol);
        bool SetStatic(ZoneLightingTarget target, ZoneLightingProtocol protocol, IList<RgbColor> colors, int brightness);
        bool SetAnimation(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect, int brightness);
        bool SetAudioLevel(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect,
            int brightness, int innerBrightness, int outerBrightness);
        bool SetBrightness(ZoneLightingTarget target, ZoneLightingProtocol protocol, int brightness);
    }

    internal sealed class WmiZoneLightingHardware : IZoneLightingHardware
    {
        private const uint WmiCommandId = 131081; // 0x20009

        private readonly Func<uint, byte[], int, bool, byte[]> read;

        public WmiZoneLightingHardware()
            : this(Send)
        {
        }

        internal WmiZoneLightingHardware(Func<uint, byte[], int, bool, byte[]> read)
        {
            this.read = read ?? throw new ArgumentNullException("read");
        }

        public ZoneLightingState ReadKeyboardState(ZoneLightingProtocol protocol)
        {
            var state = new ZoneLightingState();
            byte[] colorReport = read(2, new byte[] { 0 }, 128, false);
            if (colorReport != null && colorReport.Length >= 37)
                state.ZoneColors = BasicFourZoneProtocol.ParseStaticColors(colorReport).ToList();
            byte[] brightnessReport = read(4, new byte[] { 0 }, 128, false);
            if (brightnessReport != null && brightnessReport.Length > 0)
                state.Brightness = brightnessReport[0];
            // 0x0C 是 FourZoneAni 的动画状态查询；Normal 和 Basic 单区/四区 BIOS 不提供该命令。
            byte[] animationReport = protocol == ZoneLightingProtocol.Dojo
                ? read(12, new byte[4], 4, false)
                : null;
            if (animationReport != null && animationReport.Length > 0)
                state.AnimationEffect = animationReport[0];
            if (colorReport == null && brightnessReport == null && animationReport == null)
                throw new InvalidOperationException("BIOS 未返回四分区键盘状态。");
            return state;
        }

        public bool SetStatic(ZoneLightingTarget target, ZoneLightingProtocol protocol, IList<RgbColor> colors, int brightness)
        {
            ValidateColors(colors);
            ValidateBrightness(brightness);
            if (protocol == ZoneLightingProtocol.Dojo)
            {
                byte[] data = DojoProtocol.BuildStaticData(colors, brightness, TargetByte(target));
                return Send(11, data, 0, true) != null;
            }

            byte[] table = Send(2, new byte[] { 0 }, 128, true);
            // ParseStaticColors 同时执行 37 字节边界检查，避免修改短报告。
            BasicFourZoneProtocol.ParseStaticColors(table);
            for (int i = 0; i < 4; i++)
            {
                int offset = 25 + (i * 3);
                table[offset] = colors[i].R;
                table[offset + 1] = colors[i].G;
                table[offset + 2] = colors[i].B;
            }
            return Send(3, table, 0, true) != null;
        }

        public bool SetAnimation(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect, int brightness)
        {
            if (effect == null)
                throw new ArgumentNullException("effect");
            ValidateBrightness(brightness);
            if (protocol == ZoneLightingProtocol.Dojo)
            {
                byte[] data = DojoProtocol.BuildAnimationData((byte)effect.Effect, effect.Speed, effect.Direction,
                    effect.Themes, effect.Colors, brightness, TargetByte(target));
                return Send(11, data, 0, true) != null;
            }

            byte basicEffect;
            if (effect.Effect == 2)
                basicEffect = 2;
            else if (effect.Effect == 4)
                basicEffect = 1;
            else
                throw new InvalidOperationException("BasicFourZone 仅支持颜色循环和呼吸动画。");
            IList<RgbColor> colors = effect.Colors;
            if (colors == null || colors.Count == 0)
                colors = new[] { RgbColor.White };
            byte[] basicData = BasicFourZoneProtocol.BuildAnimationData(basicEffect, effect.Speed, colors, (byte)brightness);
            return Send(7, basicData, 0, true) != null;
        }

        public bool SetAudioLevel(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect,
            int brightness, int innerBrightness, int outerBrightness)
        {
            if (protocol != ZoneLightingProtocol.Dojo || effect == null || effect.Effect != 8)
                return false;
            ValidateBrightness(brightness);
            byte[] data = DojoProtocol.BuildAnimationData(8, effect.Speed, effect.Direction,
                effect.Themes, effect.Colors, brightness, TargetByte(target), innerBrightness, outerBrightness);
            // 实时音频帧只更新能量，不进入 Flash 保存路径。
            return Send(11, data, 0, true) != null;
        }

        public bool SetBrightness(ZoneLightingTarget target, ZoneLightingProtocol protocol, int brightness)
        {
            ValidateBrightness(brightness);
            if (protocol == ZoneLightingProtocol.Dojo)
            {
                byte[] data = new byte[128];
                data[0] = TargetByte(target);
                data[3] = (byte)brightness;
                return Send(11, data, 0, true) != null;
            }
            return Send(5, new byte[] { (byte)brightness, 0, 0, 0 }, 0, true) != null;
        }

        private static byte[] Send(uint commandType, byte[] data, int outputSize, bool throwOnError)
        {
            uint returnCode;
            string error;
            byte[] result = OmenHardware.SendOmenBiosWmiEx(commandType, data, outputSize, WmiCommandId, out returnCode, out error);
            if (throwOnError && result == null)
                throw new InvalidOperationException(string.IsNullOrEmpty(error) ? "BIOS WMI 灯控命令失败。" : error);
            return result;
        }

        private static byte TargetByte(ZoneLightingTarget target)
        {
            return target == ZoneLightingTarget.LightBar ? (byte)0 : (byte)1;
        }

        private static void ValidateColors(IList<RgbColor> colors)
        {
            if (colors == null || colors.Count != 4)
                throw new ArgumentException("四分区灯效必须提供四个区域颜色。", "colors");
        }

        private static void ValidateBrightness(int brightness)
        {
            if (brightness < 0 || brightness > 255)
                throw new ArgumentOutOfRangeException("brightness", "BIOS 分区亮度必须为 0～255。");
        }
    }

    internal interface IMcuZoneLightingCommands
    {
        Task<int> OpenDevice(int productId, int vendorId, string interfaceId);
        Task<bool> SetKeyboardLightingOn(int handle);
        Task<bool> SetKeyboardBrightness(int handle, int brightness);
        Task<bool> SetLightingEffect(int handle, LightingSetting setting, LightingEffectTarget target);
        Task<bool> StoreLightingToFlash(int handle, LightingEffectTarget target);
        Task<bool> SetKeyboardLightingOff(int handle);
    }

    internal sealed class SdkMcuZoneLightingCommands : IMcuZoneLightingCommands
    {
        internal static readonly SdkMcuZoneLightingCommands Instance = new SdkMcuZoneLightingCommands();
        private SdkMcuZoneLightingCommands() { }
        public Task<int> OpenDevice(int productId, int vendorId, string interfaceId) => McuGeneralHelper.OpenDevice(productId, vendorId, interfaceId);
        public Task<bool> SetKeyboardLightingOn(int handle) => McuGeneralHelper.SetKeyboardLightingOn(handle);
        public Task<bool> SetKeyboardBrightness(int handle, int brightness) => McuGeneralHelper.SetKeyboardBrightness(handle, brightness);
        public Task<bool> SetLightingEffect(int handle, LightingSetting setting, LightingEffectTarget target) => McuGeneralHelper.SetLightingEffect(handle, setting, target);
        public Task<bool> StoreLightingToFlash(int handle, LightingEffectTarget target) => McuGeneralHelper.StoreLightingToFlash(handle, target);
        public Task<bool> SetKeyboardLightingOff(int handle) => McuGeneralHelper.SetKeyboardLightingOff(handle);
    }

    internal sealed class McuZoneLightingHardware : IZoneLightingHardware
    {
        private readonly IList<PerKeyEndpoint> endpoints;
        private readonly IMcuZoneLightingCommands commands;
        private readonly Func<PerKeyEndpoint, bool> endpointPresent;
        private int handle;
        private bool audioSessionActive;

        public McuZoneLightingHardware(IList<PerKeyEndpoint> endpoints)
            : this(endpoints, SdkMcuZoneLightingCommands.Instance, NotebookHidEndpointValidator.IsPresent)
        {
        }

        internal McuZoneLightingHardware(IList<PerKeyEndpoint> endpoints, IMcuZoneLightingCommands commands,
            Func<PerKeyEndpoint, bool> endpointPresent)
        {
            if (endpoints == null || endpoints.Count == 0)
                throw new ArgumentException("没有四分区动画 MCU 端点。", "endpoints");
            this.endpoints = endpoints;
            this.commands = commands ?? throw new ArgumentNullException("commands");
            this.endpointPresent = endpointPresent ?? throw new ArgumentNullException("endpointPresent");
        }

        public ZoneLightingState ReadKeyboardState(ZoneLightingProtocol protocol)
        {
            return null;
        }

        public bool SetStatic(ZoneLightingTarget target, ZoneLightingProtocol protocol, IList<RgbColor> colors, int brightness)
        {
            return ApplyStaticAsync(target, colors.ToArray(), protocol, brightness, CancellationToken.None).GetAwaiter().GetResult();
        }

        public bool SetAnimation(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect, int brightness)
        {
            return ApplyAnimationAsync(target, effect, protocol, brightness, CancellationToken.None).GetAwaiter().GetResult();
        }

        public bool SetAudioLevel(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect,
            int brightness, int innerBrightness, int outerBrightness)
        {
            return ApplyAudioLevelAsync(target, effect, protocol, brightness, innerBrightness, outerBrightness,
                CancellationToken.None).GetAwaiter().GetResult();
        }

        public bool SetBrightness(ZoneLightingTarget target, ZoneLightingProtocol protocol, int brightness)
        {
            return SetBrightnessAsync(target, brightness, protocol, CancellationToken.None).GetAwaiter().GetResult();
        }

        public async Task<bool> ApplyStaticAsync(ZoneLightingTarget target, IReadOnlyList<RgbColor> colors,
            ZoneLightingProtocol protocol, int brightness, CancellationToken cancellationToken)
        {
            if (target != ZoneLightingTarget.Keyboard || protocol != ZoneLightingProtocol.DojoMcu)
                return false;
            if (colors == null || colors.Count != 4)
                return false;
            audioSessionActive = false;
            RgbColor[] normalized = colors.ToArray();
            if (!await OpenAsync().ConfigureAwait(false) ||
                !await commands.SetKeyboardLightingOn(handle).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            if (brightness >= 0 && brightness <= 100 &&
                !await commands.SetKeyboardBrightness(handle, brightness).ConfigureAwait(false))
                return false;
            if (!await commands.SetLightingEffect(handle, BuildStaticSetting(normalized), LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            // OCC 的 FourZoneAni 静态路径默认保存到 Flash。
            return await commands.StoreLightingToFlash(handle, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
        }

        internal static LightingSetting BuildStaticSetting(IList<RgbColor> colors)
        {
            if (colors == null || colors.Count != 4)
                throw new ArgumentException("FourZoneAni MCU 需要四个区域颜色。", "colors");
            return new LightingSetting
            {
                Effect = McuLightingEffects.Static,
                Brightness = 0,
                ShowMode = 1,
                ColorNumber = 3,
                R1 = colors[0].R, G1 = colors[0].G, B1 = colors[0].B,
                R2 = colors[1].R, G2 = colors[1].G, B2 = colors[1].B,
                R3 = colors[2].R, G3 = colors[2].G, B3 = colors[2].B,
                R4 = colors[3].R, G4 = colors[3].G, B4 = colors[3].B
            };
        }

        public async Task<bool> ApplyAnimationAsync(ZoneLightingTarget target, LightingEffectProfile effect,
            ZoneLightingProtocol protocol, int brightness, CancellationToken cancellationToken)
        {
            if (target != ZoneLightingTarget.Keyboard || protocol != ZoneLightingProtocol.DojoMcu || effect == null)
                return false;
            if (effect.Effect == McuLightingEffects.AudioPulse)
                throw new InvalidOperationException("MCU Audio Pulse 必须由实时音频运行器驱动。");
            audioSessionActive = false;
            if (!await OpenAsync().ConfigureAwait(false) ||
                !await commands.SetKeyboardLightingOn(handle).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            if (brightness >= 0 && brightness <= 100 &&
                !await commands.SetKeyboardBrightness(handle, brightness).ConfigureAwait(false))
                return false;
            LightingSetting setting = BuildAnimationSetting(effect);
            if (!await commands.SetLightingEffect(handle, setting, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            // OCC 的 FourZoneAni 动画路径默认保存到 Flash。
            return await commands.StoreLightingToFlash(handle, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
        }

        internal static LightingSetting BuildAnimationSetting(LightingEffectProfile effect)
        {
            if (effect == null)
                throw new ArgumentNullException("effect");
            var setting = new LightingSetting
            {
                Effect = (byte)effect.Effect,
                Brightness = 0,
                LedSpeed = (byte)effect.Speed,
                RaindropFrequency = (byte)effect.Speed,
                // OCC MCU AnimationDirection.LEFT=2、RIGHT=3。
                Direction = (byte)(effect.Direction == 1 ? 3 : 2),
                ColorNumber = 4,
                ShowMode = MapShowMode(effect.Themes)
            };
            if (effect.Themes == 4 && effect.Colors != null && effect.Colors.Count > 0)
            {
                setting.ColorNumber = MapColorNumber(effect.Colors.Count);
                setting.ShowMode = effect.Colors.Count == 1 ? (byte)0 : (byte)1;
            }
            ApplyColors(setting, effect.Colors);
            return setting;
        }

        public async Task<bool> ApplyAudioLevelAsync(ZoneLightingTarget target, LightingEffectProfile effect,
            ZoneLightingProtocol protocol, int brightness, int innerBrightness, int outerBrightness,
            CancellationToken cancellationToken)
        {
            if (target != ZoneLightingTarget.Keyboard || protocol != ZoneLightingProtocol.DojoMcu || effect == null ||
                effect.Effect != McuLightingEffects.AudioPulse || innerBrightness < 0 || innerBrightness > 100 ||
                outerBrightness < 0 || outerBrightness > 100)
                return false;
            if (!await OpenAsync().ConfigureAwait(false))
                return false;
            if (!audioSessionActive)
            {
                if (!await commands.SetKeyboardLightingOn(handle).ConfigureAwait(false))
                    return false;
                cancellationToken.ThrowIfCancellationRequested();
                if (brightness >= 0 && brightness <= 100 &&
                    !await commands.SetKeyboardBrightness(handle, brightness).ConfigureAwait(false))
                    return false;
            }
            LightingSetting setting = BuildAudioSetting(effect, innerBrightness, outerBrightness);
            cancellationToken.ThrowIfCancellationRequested();
            // OCC 音频线程只更新实时帧，不逐帧写 Flash。
            bool applied = await commands.SetLightingEffect(handle, setting, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
            audioSessionActive = applied;
            return applied;
        }

        internal static LightingSetting BuildAudioSetting(LightingEffectProfile effect, int innerBrightness, int outerBrightness)
        {
            LightingSetting setting = BuildAnimationSetting(effect);
            setting.Effect = McuLightingEffects.AudioPulse;
            setting.InnerBrightness = (byte)innerBrightness;
            setting.OuterBrightness = (byte)outerBrightness;
            return setting;
        }

        private static byte MapShowMode(int theme)
        {
            switch (theme)
            {
                case 0: return 5;
                case 1: return 2;
                case 2: return 3;
                case 3: return 4;
                default: return 2;
            }
        }

        private static byte MapColorNumber(int count)
        {
            switch (count)
            {
                case 1: return 0;
                case 2: return 1;
                case 3: return 2;
                case 4: return 3;
                case 5: return 5;
                case 6: return 6;
                default: return 4;
            }
        }

        private static void ApplyColors(LightingSetting setting, IList<RgbColor> colors)
        {
            if (colors == null)
                return;
            for (int i = 0; i < colors.Count && i < 6; i++)
            {
                int slot = i + 1;
                typeof(LightingSetting).GetField("R" + slot)?.SetValue(setting, colors[i].R);
                typeof(LightingSetting).GetField("G" + slot)?.SetValue(setting, colors[i].G);
                typeof(LightingSetting).GetField("B" + slot)?.SetValue(setting, colors[i].B);
            }
        }

        public async Task<bool> SetBrightnessAsync(ZoneLightingTarget target, int brightness,
            ZoneLightingProtocol protocol, CancellationToken cancellationToken)
        {
            if (target != ZoneLightingTarget.Keyboard || protocol != ZoneLightingProtocol.DojoMcu || brightness < 0 || brightness > 100)
                return false;
            audioSessionActive = false;
            if (brightness == 0)
                return await SetOffAsync(target, protocol, cancellationToken).ConfigureAwait(false);
            if (!await OpenAsync().ConfigureAwait(false) ||
                !await commands.SetKeyboardLightingOn(handle).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            return await commands.SetKeyboardBrightness(handle, brightness).ConfigureAwait(false);
        }

        public async Task<bool> SetOffAsync(ZoneLightingTarget target, ZoneLightingProtocol protocol, CancellationToken cancellationToken)
        {
            if (target != ZoneLightingTarget.Keyboard || protocol != ZoneLightingProtocol.DojoMcu || !await OpenAsync().ConfigureAwait(false))
                return false;
            audioSessionActive = false;
            cancellationToken.ThrowIfCancellationRequested();
            if (!await commands.SetKeyboardLightingOff(handle).ConfigureAwait(false))
                return false;
            // OCC 的 FourZoneAni 关闭路径同样保存关闭状态。
            return await commands.StoreLightingToFlash(handle, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
        }

        private async Task<bool> OpenAsync()
        {
            if (handle > 0)
                return true;
            foreach (PerKeyEndpoint endpoint in endpoints)
            {
                if (!endpointPresent(endpoint))
                    continue;
                int opened = await commands.OpenDevice(endpoint.ProductId, endpoint.VendorId, endpoint.InterfaceId).ConfigureAwait(false);
                if (opened > 0)
                {
                    handle = opened;
                    return true;
                }
            }
            return false;
        }
    }

    internal sealed class CompositeZoneLightingHardware : IZoneLightingHardware
    {
        private readonly IZoneLightingHardware wmi;
        private readonly IZoneLightingHardware mcu;
        private readonly bool mcuStateOnly;

        public CompositeZoneLightingHardware(IZoneLightingHardware wmi, IZoneLightingHardware mcu, bool mcuStateOnly = false)
        {
            this.wmi = wmi;
            this.mcu = mcu;
            this.mcuStateOnly = mcuStateOnly;
        }

        private IZoneLightingHardware Select(ZoneLightingProtocol protocol)
        {
            return protocol == ZoneLightingProtocol.DojoMcu ? mcu : wmi;
        }

        public ZoneLightingState ReadKeyboardState(ZoneLightingProtocol protocol)
        { return mcuStateOnly ? null : wmi.ReadKeyboardState(protocol); }
        public bool SetStatic(ZoneLightingTarget target, ZoneLightingProtocol protocol, IList<RgbColor> colors, int brightness)
        { return Select(protocol).SetStatic(target, protocol, colors, brightness); }
        public bool SetAnimation(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect, int brightness)
        { return Select(protocol).SetAnimation(target, protocol, effect, brightness); }
        public bool SetAudioLevel(ZoneLightingTarget target, ZoneLightingProtocol protocol, LightingEffectProfile effect,
            int brightness, int innerBrightness, int outerBrightness)
        { return Select(protocol).SetAudioLevel(target, protocol, effect, brightness, innerBrightness, outerBrightness); }
        public bool SetBrightness(ZoneLightingTarget target, ZoneLightingProtocol protocol, int brightness)
        { return Select(protocol).SetBrightness(target, protocol, brightness); }
    }

    internal sealed class ZoneAudioLightingSink : IAudioLightingSink
    {
        private readonly ZoneLightingAdapter adapter;
        private readonly ZoneLightingTarget target;
        private readonly ZoneLightingProtocol protocol;
        private readonly LightingEffectProfile effect;
        private readonly int brightness;

        public ZoneAudioLightingSink(ZoneLightingAdapter adapter, ZoneLightingTarget target,
            ZoneLightingProtocol protocol, LightingEffectProfile effect, int brightness)
        {
            this.adapter = adapter ?? throw new ArgumentNullException("adapter");
            this.target = target;
            this.protocol = protocol;
            this.effect = effect ?? throw new ArgumentNullException("effect");
            this.brightness = brightness;
        }

        public Task<LightingResult> ApplyAudioLevelAsync(int innerBrightness, int outerBrightness, IList<RgbColor> colors)
        {
            return adapter.ApplyAudioLevelAsync(target, protocol, effect, brightness,
                innerBrightness, outerBrightness, colors);
        }
    }

    internal sealed class ZoneLightingAdapter : IDisposable
    {
        private readonly IZoneLightingHardware hardware;
        private readonly SerialLightingQueue queue;
        private readonly bool ownsQueue;
        private bool disposed;

        public ZoneLightingAdapter(IZoneLightingHardware hardware)
            : this(hardware, new SerialLightingQueue(), true)
        {
        }

        internal ZoneLightingAdapter(IZoneLightingHardware hardware, SerialLightingQueue queue)
            : this(hardware, queue, false)
        {
        }

        private ZoneLightingAdapter(IZoneLightingHardware hardware, SerialLightingQueue queue, bool ownsQueue)
        {
            this.hardware = hardware ?? throw new ArgumentNullException("hardware");
            this.queue = queue ?? throw new ArgumentNullException("queue");
            this.ownsQueue = ownsQueue;
        }

        public async Task<ZoneLightingStateResult> ReadKeyboardStateAsync(ZoneLightingProtocol protocol)
        {
            ZoneLightingState state = null;
            LightingResult result = await Run(() =>
            {
                state = hardware.ReadKeyboardState(protocol);
                return true;
            }, "四分区状态已刷新。").ConfigureAwait(false);
            return new ZoneLightingStateResult { State = state, Result = result };
        }

        public Task<LightingResult> ApplyStaticAsync(ZoneLightingTarget target, ZoneLightingProtocol protocol,
            IList<RgbColor> colors, int brightness)
        {
            RgbColor[] snapshot = colors == null ? null : colors.ToArray();
            return Run(() => hardware.SetStatic(target, protocol, snapshot, brightness), TargetName(target) + "静态颜色已应用。", true);
        }

        public Task<LightingResult> ApplyAnimationAsync(ZoneLightingTarget target, ZoneLightingProtocol protocol,
            LightingEffectProfile effect, int brightness)
        {
            if (effect == null)
                return Task.FromResult(LightingResult.Fail("分区动画配置为空。"));
            if ((protocol == ZoneLightingProtocol.Dojo && effect.Effect == 8) ||
                (protocol == ZoneLightingProtocol.DojoMcu && effect.Effect == McuLightingEffects.AudioPulse))
                return Task.FromResult(LightingResult.Fail("Audio Pulse 必须由实时音频运行器驱动。"));
            if (protocol == ZoneLightingProtocol.BasicFourZone && effect.Effect != 2 && effect.Effect != 4)
                return Task.FromResult(LightingResult.Fail("BasicFourZone 仅支持颜色循环和呼吸动画。"));
            LightingEffectProfile snapshot = CloneEffect(effect);
            return Run(() => hardware.SetAnimation(target, protocol, snapshot, brightness), TargetName(target) + "动画已应用。", true);
        }

        public Task<LightingResult> ApplyAudioLevelAsync(ZoneLightingTarget target, ZoneLightingProtocol protocol,
            LightingEffectProfile effect, int brightness, int innerBrightness, int outerBrightness, IList<RgbColor> colors)
        {
            LightingEffectProfile snapshot = CloneEffect(effect);
            snapshot.Colors = colors == null ? new List<RgbColor>() : new List<RgbColor>(colors);
            return Run(() => hardware.SetAudioLevel(target, protocol, snapshot, brightness, innerBrightness, outerBrightness),
                TargetName(target) + "音频帧已应用。", true);
        }

        public Task<LightingResult> SetBrightnessAsync(ZoneLightingTarget target, ZoneLightingProtocol protocol, int brightness)
        {
            return Run(() => hardware.SetBrightness(target, protocol, brightness), TargetName(target) + "亮度已应用。");
        }

        public Task<LightingResult> SetOffAsync(ZoneLightingTarget target, ZoneLightingProtocol protocol)
        {
            return Run(() => hardware.SetBrightness(target, protocol, 0), TargetName(target) + "灯光已关闭。", true);
        }

        private Task<LightingResult> Run(Func<bool> operation, string successMessage, bool replacePending = false)
        {
            if (disposed)
                return Task.FromResult(LightingResult.Fail("分区灯控适配器已释放。"));
            try
            {
                return queue.Enqueue(async token =>
                {
                    token.ThrowIfCancellationRequested();
                    bool success = await Task.Run(operation, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return success ? LightingResult.Ok(successMessage) : LightingResult.Fail("BIOS 拒绝了分区灯控命令。");
                }, replacePending);
            }
            catch (Exception ex)
            {
                return Task.FromResult(LightingResult.Fail(ex.Message));
            }
        }

        private static LightingEffectProfile CloneEffect(LightingEffectProfile effect)
        {
            if (effect == null)
                return null;
            return new LightingEffectProfile
            {
                Effect = effect.Effect,
                Scheme = effect.Scheme,
                Themes = effect.Themes,
                Speed = effect.Speed,
                Direction = effect.Direction,
                Size = effect.Size,
                SaveToFlash = effect.SaveToFlash,
                Colors = effect.Colors == null ? new List<RgbColor>() : new List<RgbColor>(effect.Colors)
            };
        }

        private static string TargetName(ZoneLightingTarget target)
        {
            return target == ZoneLightingTarget.LightBar ? "灯条" : "四分区键盘";
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (ownsQueue)
                queue.Dispose();
        }
    }
}
