using System;
using System.Collections.Generic;
using System.Linq;

namespace OmenSuperHub.App.Lighting
{
    internal static class NotebookLightingCatalog
    {
        private static readonly int[] StandardEffects = new[] { McuLightingEffects.Static }
            .Concat(McuLightingEffects.KeyboardEffects).ToArray();

        public static LightingDeviceDescriptor Resolve(string deviceType, string ssid, string cycle)
        {
            if (string.IsNullOrWhiteSpace(deviceType))
                return null;

            LightingDeviceDescriptor descriptor;
            switch (deviceType)
            {
                case "BasicFourZone":
                    descriptor = Create(deviceType, LightingTransportKind.BiosWmi,
                        LightingCapabilities.Static | LightingCapabilities.Animation | LightingCapabilities.FourZone | LightingCapabilities.Brightness);
                    break;
                case "Rockstar":
                    // OCC FourZoneModule 为 Rockstar 提供四区键盘 UI；键盘使用 BIOS WMI，而非逐键 MCU。
                    descriptor = Create(deviceType, LightingTransportKind.BiosWmi,
                        LightingCapabilities.Static | LightingCapabilities.Animation | LightingCapabilities.FourZone | LightingCapabilities.Brightness);
                    descriptor.ValidationNote = "官方 Rockstar 四区键盘与默认灯效已覆盖；Logo/独立机箱灯条不属于此键盘适配器。";
                    break;
                case "Celsius":
                case "Rowdy":
                    descriptor = Create(deviceType, LightingTransportKind.McuHid,
                        LightingCapabilities.Static | LightingCapabilities.Animation | LightingCapabilities.Audio |
                        LightingCapabilities.FourZone | LightingCapabilities.Brightness);
                    descriptor.DefaultZoneProtocol = ZoneLightingProtocol.DojoMcu;
                    descriptor.PerKeyEndpoints.AddRange(deviceType == "Celsius"
                        ? Endpoints(deviceType, cycle, 3141, "mi_03", 32030, 32029)
                        : Endpoints(deviceType, cycle, 3141, "mi_03", 32029));
                    descriptor.ValidationNote = "官方 2612.3 FourZoneAni MCU；仅四分区动画，不按逐键 RGB 处理。";
                    break;
                case "Dojo":
                    bool fourZoneOnly = string.Equals(cycle, "25C1", StringComparison.OrdinalIgnoreCase) || cycle == "251";
                    descriptor = Create(deviceType, fourZoneOnly ? LightingTransportKind.BiosWmi : LightingTransportKind.McuHid,
                        LightingCapabilities.Static | LightingCapabilities.Animation | LightingCapabilities.Flash |
                        LightingCapabilities.LightBar | LightingCapabilities.Brightness |
                        (fourZoneOnly ? LightingCapabilities.FourZone :
                            LightingCapabilities.PerKey | LightingCapabilities.Audio));
                    descriptor.DefaultZoneProtocol = ZoneLightingProtocol.Dojo;
                    descriptor.LightBarDefaultZoneProtocol = ZoneLightingProtocol.Dojo;
                    if (!fourZoneOnly)
                        descriptor.PerKeyEndpoints.AddRange(Endpoints(deviceType, cycle, 3426, "mi_03", 21695, 12479));
                    break;
                case "Vibrance":
                    descriptor = PerKey(deviceType, cycle, 3426, "mi_03", 21695, 12479);
                    break;
                case "Modena":
                    descriptor = Create(deviceType, LightingTransportKind.McuHid,
                        LightingCapabilities.Static | LightingCapabilities.Animation | LightingCapabilities.PerKey |
                        LightingCapabilities.Audio | LightingCapabilities.Flash | LightingCapabilities.Brightness);
                    // OCC 2612.3 ModenaKBLightingModel：VID 8137、PID 8760、mi_02；112 个键槽加 20 个零字节。
                    descriptor.PerKeyEndpoints.AddRange(Endpoints(deviceType, cycle, 8137, "mi_02", 8760));
                    descriptor.Validation = ValidationStatus.Verified;
                    descriptor.ValidationNote = "已内置官方 112 键槽 Global/UK 布局及 132 字节静态包；仍需 Modena 真机验收。";
                    break;
                case "Ralph":
                    descriptor = PerKey(deviceType, cycle, 1121, "mi_02", 20123);
                    break;
                case "Cybug":
                    descriptor = PerKey(deviceType, cycle, 1121, "mi_02", 20122);
                    break;
                case "Brunobear":
                case "Quaker":
                    descriptor = PerKey(deviceType, cycle, 1121, "mi_02", 20241, 20254);
                    break;
                case "Hendricks":
                    descriptor = PerKey(deviceType, cycle, 1121, "mi_02", 20227);
                    break;
                case "Starmade":
                    descriptor = PerKey(deviceType, cycle, 1121, "mi_02", 20171);
                    break;
                case "Voco":
                    bool is25C1 = string.Equals(ssid, "8E41", StringComparison.OrdinalIgnoreCase);
                    descriptor = PerKey(deviceType, cycle, 3426, "mi_03", is25C1 ? new[] { 14010 } : new[] { 6706 });
                    break;
                default:
                    return null;
            }

            descriptor.SSID = string.IsNullOrWhiteSpace(ssid) ? "*" : ssid;
            descriptor.Cycle = string.IsNullOrWhiteSpace(cycle) ? "*" : cycle;
            bool hasLayout = KeyboardLayoutCatalog.Resolve(deviceType, cycle, 0) != null;
            descriptor.AvailableLayouts = !hasLayout
                ? new List<string>()
                : deviceType == "Dojo" || deviceType == "Vibrance"
                    ? new List<string> { "Global", "JP" }
                    : deviceType == "Modena"
                        ? new List<string> { "Global", "UK" }
                        : new List<string> { "Global" };
            return descriptor;
        }

        private static LightingDeviceDescriptor PerKey(string deviceType, string cycle, int vid, string interfaceId, params int[] pids)
        {
            LightingDeviceDescriptor descriptor = Create(deviceType, LightingTransportKind.McuHid,
                LightingCapabilities.Static | LightingCapabilities.Animation | LightingCapabilities.Audio |
                LightingCapabilities.PerKey | LightingCapabilities.Flash | LightingCapabilities.Brightness);
            descriptor.PerKeyEndpoints.AddRange(Endpoints(deviceType, cycle, vid, interfaceId, pids));
            return descriptor;
        }

        private static LightingDeviceDescriptor Create(string deviceType, LightingTransportKind transport, LightingCapabilities capabilities)
        {
            return new LightingDeviceDescriptor
            {
                DeviceType = deviceType,
                DeviceClass = DeviceClass.Notebook,
                Product = "OMEN Notebook",
                Transport = transport,
                Capabilities = capabilities,
                AvailableEffects = StandardEffects.ToList(),
                SupportsKeyboardLanguage = deviceType == "Dojo" || deviceType == "Vibrance" || deviceType == "Modena",
                Validation = ValidationStatus.Verified,
                ValidationNote = "笔记本协议映射已确认，真机状态需按验收矩阵确认。"
            };
        }

        private static IEnumerable<PerKeyEndpoint> Endpoints(string deviceType, string cycle, int vid, string interfaceId, params int[] pids)
        {
            return pids.Select(pid => new PerKeyEndpoint
            {
                DeviceType = deviceType,
                Cycle = cycle,
                ProductId = pid,
                VendorId = vid,
                InterfaceId = interfaceId,
                Validation = ValidationStatus.Verified,
                ValidationNote = "VID/PID/接口前缀来自已核对的笔记本协议映射。"
            });
        }
    }
}
