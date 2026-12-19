using System;
using HP.Omen.Core.Model.Device.Enums;
using HP.Omen.Core.Model.Device.Models;
using static OmenSuperHub.OmenHardware;

namespace OmenSuperHub {
  internal class OmenLighting {
    public static string GetKeyboardTypeName(NbKeyboardLightingType type) {
      switch (type) {
        case NbKeyboardLightingType.Normal: return Strings.KbTypeNormal;
        case NbKeyboardLightingType.FourZoneWithNumpad: return Strings.KbTypeFourZoneWithNumpad;
        case NbKeyboardLightingType.FourZoneWithoutNumpad: return Strings.KbTypeFourZoneWithoutNumpad;
        case NbKeyboardLightingType.FourZoneMCUWithNumpad: return Strings.KbTypeFourZoneMCUWithNumpad;
        case NbKeyboardLightingType.FourZoneMCUWithoutNumpad: return Strings.KbTypeFourZoneMCUWithoutNumpad;
        case NbKeyboardLightingType.RgbPerKey: return Strings.KbTypeRgbPerKey;
        case NbKeyboardLightingType.OneZoneWithNumpad: return Strings.KbTypeOneZoneWithNumpad;
        case NbKeyboardLightingType.OneZoneWithoutNumpad: return Strings.KbTypeOneZoneWithoutNumpad;
        default: return Strings.KbTypeUnknown;
      }
    }

    public enum LightingDevice {
      Keyboard = 0x01,
      LightBar = 0x00,
    }

    public static NbKeyboardLightingType GetKeyboardType() {
      // 只读查询 BIOS 键盘背光类型，不写入灯光状态。
      byte[] result = SendOmenBiosWmi(43, new byte[0], 4, 0x20008);
      if (result != null && result.Length > 0)
        return (NbKeyboardLightingType)result[0];
      return NbKeyboardLightingType.None;
    }

    public static bool IsLightBarPlatform() {
      byte[] result = SendOmenBiosWmi(1, null, 4);
      if (result != null && result.Length > 0)
        return ((result[0] >> 1) & 1) == 1;
      return false;
    }

    internal static class FourZoneSupportHelper {
      private static bool? _isSupported;
      private static bool? _isAnimationSupported;

      public static bool IsSupported(NbKeyboardLightingType kbType, DeviceEnums.DeviceType device) {
        if (!_isSupported.HasValue) {
          if (device == DeviceEnums.DeviceType.Pirates11 || (uint)(device - 6) <= 2u || (uint)(device - 14) <= 1u)
            _isSupported = GetLightingSupported() == 1;
          else
            _isSupported = kbType == NbKeyboardLightingType.FourZoneWithNumpad ||
              kbType == NbKeyboardLightingType.FourZoneWithoutNumpad ||
              kbType == NbKeyboardLightingType.FourZoneMCUWithNumpad ||
              kbType == NbKeyboardLightingType.FourZoneMCUWithoutNumpad ||
              kbType == NbKeyboardLightingType.OneZoneWithNumpad ||
              kbType == NbKeyboardLightingType.OneZoneWithoutNumpad;
        }
        return _isSupported.Value;
      }

      public static bool IsAnimationSupported(NbKeyboardLightingType kbType, DeviceEnums.DeviceType device, int cycleNumber) {
        if (!_isAnimationSupported.HasValue) {
          // OCC 对 BIOS 6/7 的 FourZoneAni 直接开放动画，不套用过高的 Cycle 门槛。
          _isAnimationSupported = kbType == NbKeyboardLightingType.FourZoneMCUWithNumpad ||
            kbType == NbKeyboardLightingType.FourZoneMCUWithoutNumpad || cycleNumber > 260;
          if (_isAnimationSupported.Value)
            return IsSupported(kbType, device);
        }
        return _isAnimationSupported.Value && IsSupported(kbType, device);
      }

      public static int GetLightingSupported() {
        byte[] result = SendOmenBiosWmi(1, null, 128, 0x20009);
        if (result != null && result.Length > 0)
          return result[0] & 0x01;
        return -1;
      }
    }
  }
}
