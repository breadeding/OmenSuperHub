using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hp.Bridge.Client.SDKs.McuSDK2;
using Hp.Bridge.Client.SDKs.McuSDK2.Common.DataStructure;
using Hp.Bridge.Client.SDKs.McuSDK2.General.Enums.Lighting;

namespace OmenSuperHub.App.Lighting
{
    internal interface IPerKeyHardware
    {
        bool IsOpen { get; }
        PerKeyEndpoint ActiveEndpoint { get; }
        Task<bool> OpenAsync(CancellationToken cancellationToken);
        Task<int> GetKeyboardLanguageAsync(CancellationToken cancellationToken);
        Task<bool> SetStaticAsync(RgbChannels channels, int brightness, bool saveToFlash, CancellationToken cancellationToken);
        Task<bool> SetAnimationAsync(LightingEffectProfile effect, int brightness, bool saveToFlash, CancellationToken cancellationToken);
        Task<bool> SetAudioLevelAsync(int innerBrightness, int outerBrightness, IList<RgbColor> colors, CancellationToken cancellationToken);
        Task<bool> SetBrightnessAsync(int brightness, CancellationToken cancellationToken);
        Task<bool> SetOffAsync(CancellationToken cancellationToken);
        Task<bool> CloseAsync();
    }

    internal interface IPerKeyDeviceInfo
    {
        Task<int> GetSlotCountAsync(CancellationToken cancellationToken);
    }

    internal static class NotebookHidEndpointValidator
    {
        public static bool IsPresent(PerKeyEndpoint endpoint)
        {
            if (endpoint == null || (endpoint.Validation != ValidationStatus.Verified && endpoint.Validation != ValidationStatus.SlotMapped))
                return false;

            string vidPid = string.Format(CultureInfo.InvariantCulture, "VID_{0:X4}&PID_{1:X4}", endpoint.VendorId, endpoint.ProductId)
                .Replace("_", string.Empty);
            string interfaceId = (endpoint.InterfaceId ?? string.Empty).Replace("_", string.Empty).ToUpperInvariant();
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'HID%'"))
                using (ManagementObjectCollection devices = searcher.Get())
                {
                    foreach (ManagementObject device in devices)
                    {
                        string deviceId = Convert.ToString(device["DeviceID"], CultureInfo.InvariantCulture) ?? string.Empty;
                        string normalized = deviceId.ToUpperInvariant().Replace("_", string.Empty);
                        if (normalized.IndexOf(vidPid, StringComparison.Ordinal) >= 0 &&
                            normalized.IndexOf(interfaceId, StringComparison.Ordinal) >= 0)
                            return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 笔记本 HID 端点验证失败：" + ex.Message);
            }
            return false;
        }

        public static List<PerKeyEndpoint> DiscoverNotebookEndpoints(string deviceType)
        {
            var endpoints = new List<PerKeyEndpoint>();
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'HID%'"))
                using (ManagementObjectCollection devices = searcher.Get())
                {
                    foreach (ManagementObject device in devices)
                    {
                        string id = Convert.ToString(device["DeviceID"], CultureInfo.InvariantCulture) ?? string.Empty;
                        Match match = Regex.Match(id, @"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4}).*?MI_(0[23])",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (!match.Success)
                            continue;
                        int vendor = int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        if (vendor != 0x0461 && vendor != 0x0D62)
                            continue;
                        int product = int.Parse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        string interfaceId = "mi_" + match.Groups[3].Value;
                        string identity = string.Format(CultureInfo.InvariantCulture, "{0:X4}:{1:X4}:{2}", vendor, product, interfaceId);
                        if (!identities.Add(identity))
                            continue;
                        endpoints.Add(new PerKeyEndpoint
                        {
                            VendorId = vendor,
                            ProductId = product,
                            InterfaceId = interfaceId,
                            DeviceType = deviceType,
                            Validation = ValidationStatus.SlotMapped,
                            ValidationNote = "端点来自本机 HID 枚举；仍需通过 MCU DeviceInfo 验证键盘类型与槽位数。"
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 通用笔记本 MCU 端点枚举失败：" + ex.Message);
            }
            return endpoints;
        }
    }

    internal sealed class McuPerKeyHardware : IPerKeyHardware, IPerKeyDeviceInfo
    {
        private readonly IList<PerKeyEndpoint> endpoints;
        private int handle;
        private bool disposed;

        public McuPerKeyHardware(IList<PerKeyEndpoint> endpoints)
        {
            if (endpoints == null || endpoints.Count == 0)
                throw new ArgumentException("没有可用的笔记本 MCU 端点。", "endpoints");
            this.endpoints = endpoints;
        }

        public bool IsOpen { get { return handle > 0; } }
        public PerKeyEndpoint ActiveEndpoint { get; private set; }

        public async Task<bool> OpenAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (IsOpen)
                return true;

            foreach (PerKeyEndpoint endpoint in endpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!NotebookHidEndpointValidator.IsPresent(endpoint))
                    continue;

                int opened = await McuGeneralHelper.OpenDevice(endpoint.ProductId, endpoint.VendorId, endpoint.InterfaceId)
                    .ConfigureAwait(false);
                if (opened > 0)
                {
                    handle = opened;
                    ActiveEndpoint = endpoint;
                    Logger.Info("已打开笔记本逐键灯控端点：" + endpoint.DeviceType +
                        string.Format(CultureInfo.InvariantCulture, " VID_{0:X4}&PID_{1:X4} {2}", endpoint.VendorId, endpoint.ProductId, endpoint.InterfaceId));
                    return true;
                }
            }
            return false;
        }

        public async Task<int> GetKeyboardLanguageAsync(CancellationToken cancellationToken)
        {
            if (!await OpenAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("未找到已验证的笔记本键盘 MCU 端点。");
            Tuple<bool, Hp.Bridge.Client.SDKs.McuSDK2.General.Enums.KeyboardLanguage> result =
                await McuGeneralHelper.GetKeyboardLanguage(handle).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result == null || !result.Item1 || (int)result.Item2 == 255)
                throw new InvalidOperationException("MCU 未返回有效的键盘语言。");
            return (int)result.Item2;
        }

        public async Task<int> GetSlotCountAsync(CancellationToken cancellationToken)
        {
            if (!await OpenAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("未找到可用的笔记本键盘 MCU 端点。");
            Tuple<bool, DeviceInfo> result = await McuGeneralHelper.GetDeviceInfo(handle).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result == null || !result.Item1 || result.Item2 == null)
                throw new InvalidOperationException("MCU 未返回设备信息。");
            DeviceInfo info = result.Item2;
            if (info._deviceID == null || info._deviceID.Length == 0 || info._deviceID[0] != 1)
                throw new InvalidOperationException("发现的 MCU 不是内置键盘，已停止通用逐键适配。");
            KeyboardLayout knownLayout = KeyboardLayoutCatalog.Resolve(endpoints[0].DeviceType, "0", 0);
            if (knownLayout == null || knownLayout.PacketLength <= 0)
                throw new InvalidOperationException("官方 SDK 不公开该机型槽位数，且仓库没有可验证的槽位映射；保持只读。");
            return knownLayout.PacketLength;
        }

        public async Task<bool> SetStaticAsync(RgbChannels channels, int brightness, bool saveToFlash, CancellationToken cancellationToken)
        {
            if (channels == null)
                throw new ArgumentNullException("channels");
            if (!await OpenAsync(cancellationToken).ConfigureAwait(false))
                return false;
            if (!await McuGeneralHelper.SetKeyboardLightingOn(handle).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            if (brightness >= 0 && brightness <= 100 &&
                !await McuGeneralHelper.SetKeyboardBrightness(handle, brightness).ConfigureAwait(false))
                return false;
            if (!await McuGeneralHelper.SetKeyboardStaticLighting(handle, channels.Red, channels.Green, channels.Blue).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            return !saveToFlash || await McuGeneralHelper.StoreLightingToFlash(handle, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
        }

        public async Task<bool> SetAnimationAsync(LightingEffectProfile effect, int brightness, bool saveToFlash, CancellationToken cancellationToken)
        {
            LightingEffectValidator.Validate(effect);
            if (!await OpenAsync(cancellationToken).ConfigureAwait(false))
                return false;
            if (!await McuGeneralHelper.SetKeyboardLightingOn(handle).ConfigureAwait(false))
                return false;
            if (brightness >= 0 && brightness <= 100 &&
                !await McuGeneralHelper.SetKeyboardBrightness(handle, brightness).ConfigureAwait(false))
                return false;
            LightingSetting setting = CreateSetting(effect, brightness, 100, 100, endpoints[0].DeviceType);
            if (!await McuGeneralHelper.SetLightingEffect(handle, setting, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            bool persistToFlash = McuLightingEffects.ShouldPersistAnimationToFlash(endpoints[0].DeviceType, saveToFlash);
            return !persistToFlash || await McuGeneralHelper.StoreLightingToFlash(handle, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
        }

        public async Task<bool> SetAudioLevelAsync(int innerBrightness, int outerBrightness, IList<RgbColor> colors, CancellationToken cancellationToken)
        {
            if (!await OpenAsync(cancellationToken).ConfigureAwait(false))
                return false;
            LightingSetting setting = CreateAudioSetting(innerBrightness, outerBrightness, colors);
            cancellationToken.ThrowIfCancellationRequested();
            return await McuGeneralHelper.SetLightingEffect(handle, setting, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
        }

        public async Task<bool> SetBrightnessAsync(int brightness, CancellationToken cancellationToken)
        {
            if (brightness < 0 || brightness > 100)
                throw new ArgumentOutOfRangeException("brightness");
            if (!await OpenAsync(cancellationToken).ConfigureAwait(false))
                return false;
            return await McuGeneralHelper.SetKeyboardBrightness(handle, brightness).ConfigureAwait(false);
        }

        public async Task<bool> SetOffAsync(CancellationToken cancellationToken)
        {
            if (!await OpenAsync(cancellationToken).ConfigureAwait(false))
                return false;
            if (!await McuGeneralHelper.SetKeyboardLightingOff(handle).ConfigureAwait(false))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            // Starmade ResetLighting 与 Modena SetOffLighting 在关闭后保存到 Flash。
            if (McuLightingEffects.UsesOfficialDraxProtocol(endpoints[0].DeviceType))
                return await McuGeneralHelper.StoreLightingToFlash(handle, LightingEffectTarget.ALL_LED_AREA).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> CloseAsync()
        {
            if (handle <= 0)
                return true;
            int closing = handle;
            handle = 0;
            ActiveEndpoint = null;
            return await McuGeneralHelper.CloseDevice(closing).ConfigureAwait(false);
        }

        internal static LightingSetting CreateAudioSetting(int innerBrightness, int outerBrightness, IList<RgbColor> colors)
        {
            LightingSetting setting = new LightingSetting
            {
                Effect = 14,
                InnerBrightness = (byte)ClampLevel(innerBrightness),
                OuterBrightness = (byte)ClampLevel(outerBrightness)
            };
            if (colors != null)
            {
                // 官方 Starmade 音频实现从 R1/G1/B1 开始：外环 Bass、内环 Treble。
                for (int i = 0; i < 6 && i < colors.Count; i++)
                {
                    RgbColor color = colors[i];
                    typeof(LightingSetting).GetField("R" + (i + 1)).SetValue(setting, color.R);
                    typeof(LightingSetting).GetField("G" + (i + 1)).SetValue(setting, color.G);
                    typeof(LightingSetting).GetField("B" + (i + 1)).SetValue(setting, color.B);
                }
            }
            return setting;
        }

        private static LightingSetting CreateSetting(LightingEffectProfile effect, int brightness, int inner, int outer, string deviceType)
        {
            return CreateAnimationSetting(effect, brightness, inner, outer, deviceType);
        }

        internal static LightingSetting CreateAnimationSetting(LightingEffectProfile effect, int brightness,
            int inner, int outer, string deviceType)
        {
            if (effect == null)
                throw new ArgumentNullException("effect");
            IList<RgbColor> colors = effect.Colors ?? new List<RgbColor>();
            bool oneBasedColors = string.Equals(deviceType, "Starmade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(deviceType, "Modena", StringComparison.OrdinalIgnoreCase);
            bool officialCustomColors = oneBasedColors && effect.Scheme != 0 && colors.Count > 0;
            int colorCount = oneBasedColors && !officialCustomColors ? 0 : colors.Count;
            int firstColorSlot = oneBasedColors ? 1 : 0;

            LightingSetting setting = new LightingSetting
            {
                Effect = (byte)McuLightingEffects.MapPerKeyEffect(deviceType, effect.Effect),
                ShowMode = (byte)(oneBasedColors
                    ? officialCustomColors ? (colors.Count == 1 ? 0 : 1) : effect.Themes
                    : effect.Scheme),
                ColorNumber = (byte)(oneBasedColors
                    ? officialCustomColors ? colors.Count - 1 : 4
                    : colors.Count),
                LedSpeed = (byte)effect.Speed,
                Brightness = (byte)Math.Max(0, Math.Min(100, brightness)),
                Direction = (byte)effect.Direction,
                RippleSize = (byte)effect.Size,
                RaindropFrequency = (byte)effect.Size,
                Intensity = (byte)effect.Size,
                InnerBrightness = (byte)inner,
                OuterBrightness = (byte)outer
            };
            for (int i = 0; i < 7 && i < colorCount; i++)
            {
                RgbColor color = colors[i];
                int slot = i + firstColorSlot;
                typeof(LightingSetting).GetField("R" + slot).SetValue(setting, color.R);
                typeof(LightingSetting).GetField("G" + slot).SetValue(setting, color.G);
                typeof(LightingSetting).GetField("B" + slot).SetValue(setting, color.B);
            }
            return setting;
        }

        private static int ClampLevel(int value)
        {
            return Math.Max(0, Math.Min(100, value));
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
                throw new ObjectDisposedException("McuPerKeyHardware");
        }

        public void Dispose()
        {
            disposed = true;
        }
    }
}
