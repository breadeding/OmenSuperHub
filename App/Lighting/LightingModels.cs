using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace OmenSuperHub.App.Lighting
{
    internal enum DeviceClass
    {
        Notebook = 0
    }

    [Flags]
    internal enum LightingCapabilities
    {
        None = 0,
        Static = 1,
        Animation = 2,
        Audio = 4,
        PerKey = 8,
        FourZone = 16,
        LightBar = 32,
        Flash = 64,
        Brightness = 128
    }

    internal enum LightingTransportKind
    {
        BiosWmi,
        McuHid
    }

    internal enum LightingMode
    {
        Off = 0,
        Static = 1,
        Animation = 2,
        Audio = 3
    }

    internal enum StartupPolicy
    {
        Restore = 0,
        PreviewOnly = 1,
        ReadOnly = 2
    }

    internal enum OwnershipMode
    {
        Automatic = 0,
        OnlyLocal = 1,
        Manual = 2
    }

    internal enum ZoneLightingTarget
    {
        Keyboard = 0,
        LightBar = 1
    }

    internal enum ZoneLightingProtocol
    {
        BasicFourZone = 0,
        Dojo = 1,
        DojoMcu = 2
    }

    internal enum NotebookKeyboardKind
    {
        Unknown = -1,
        Normal = 0,
        FourZone = 1,
        PerKeyRgb = 3,
        OneZone = 4
    }

    internal enum KeyboardControlKind
    {
        PerKey = 0,
        Zone = 1
    }

    internal enum ValidationStatus
    {
        Unknown = 0,
        Verified = 1,
        Unverified = 2,
        SlotMapped = 4
    }

    internal struct RgbColor : IEquatable<RgbColor>
    {
        public RgbColor(byte r, byte g, byte b)
        {
            R = r;
            G = g;
            B = b;
        }

        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }

        public static RgbColor Black { get { return new RgbColor(0, 0, 0); } }
        public static RgbColor White { get { return new RgbColor(255, 255, 255); } }

        public string ToHex()
        {
            return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", R, G, B);
        }

        public static RgbColor FromHex(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("颜色不能为空。", "value");

            string hex = value.Trim().TrimStart('#');
            if (hex.Length != 6)
                throw new FormatException("颜色必须使用 #RRGGBB 格式。");

            return new RgbColor(
                byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        public bool Equals(RgbColor other)
        {
            return !ReferenceEquals(other, null) && R == other.R && G == other.G && B == other.B;
        }

        public override bool Equals(object obj)
        {
            return obj is RgbColor && Equals((RgbColor)obj);
        }

        public static bool operator ==(RgbColor left, RgbColor right)
        {
            if (ReferenceEquals(left, right))
                return true;
            return !ReferenceEquals(left, null) && left.Equals(right);
        }

        public static bool operator !=(RgbColor left, RgbColor right)
        {
            return !(left == right);
        }

        public override int GetHashCode()
        {
            return (R << 16) | (G << 8) | B;
        }

        public override string ToString()
        {
            return ToHex();
        }
    }

    internal sealed class KeyboardKey
    {
        public int Index { get; set; }
        public string Name { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Width { get; set; }
        public float Height { get; set; }
    }

    internal sealed class KeyboardLayout
    {
        public string LayoutId { get; set; }
        public string DeviceType { get; set; }
        public string Language { get; set; }
        public string Cycle { get; set; }
        public int PacketLength { get; set; }
        public List<KeyboardKey> Keys { get; set; } = new List<KeyboardKey>();
        public List<Int32Range> NullRanges { get; set; } = new List<Int32Range>();
        public ValidationStatus Validation { get; set; } = ValidationStatus.Unknown;
        public string ValidationNote { get; set; } = string.Empty;

        public bool IsWritable
        {
            get
            {
                return (Validation == ValidationStatus.Verified || Validation == ValidationStatus.SlotMapped) &&
                    PacketLength > 0 && Keys.Count > 0 && PacketLength >= Keys.Count;
            }
        }

        public IEnumerable<string> UniqueKeyNames()
        {
            return Keys.Where(k => !string.IsNullOrEmpty(k.Name)).Select(k => k.Name).Distinct(StringComparer.Ordinal);
        }
    }

    internal sealed class Int32Range
    {
        public Int32Range()
        {
        }

        public Int32Range(int start, int endExclusive)
        {
            Start = start;
            EndExclusive = endExclusive;
        }

        public int Start { get; set; }
        public int EndExclusive { get; set; }
        public int Length { get { return EndExclusive - Start; } }
    }

    internal sealed class PerKeyEndpoint
    {
        public int ProductId { get; set; }
        public int VendorId { get; set; }
        public string InterfaceId { get; set; } = "mi_02";
        public string DeviceType { get; set; }
        public string Cycle { get; set; } = "*";
        public ValidationStatus Validation { get; set; } = ValidationStatus.Unverified;
        public string ValidationNote { get; set; } = string.Empty;
    }

    internal sealed class LightingDeviceDescriptor
    {
        public string DeviceType { get; set; }
        public DeviceClass DeviceClass { get; set; } = DeviceClass.Notebook;
        public string SSID { get; set; } = "*";
        public string Cycle { get; set; } = "*";
        public string Product { get; set; }
        public LightingTransportKind Transport { get; set; }
        public ZoneLightingProtocol DefaultZoneProtocol { get; set; } = ZoneLightingProtocol.BasicFourZone;
        public ZoneLightingProtocol LightBarDefaultZoneProtocol { get; set; } = ZoneLightingProtocol.BasicFourZone;
        public LightingCapabilities Capabilities { get; set; }
        public List<PerKeyEndpoint> PerKeyEndpoints { get; set; } = new List<PerKeyEndpoint>();
        public List<string> AvailableLayouts { get; set; } = new List<string>();
        public List<int> AvailableEffects { get; set; } = new List<int>();
        public bool SupportsKeyboardLanguage { get; set; }
        public ValidationStatus Validation { get; set; } = ValidationStatus.Unverified;
        public string ValidationNote { get; set; } = string.Empty;

        public bool IsPerKey
        {
            get { return (Capabilities & LightingCapabilities.PerKey) != 0; }
        }
    }

    internal sealed class LightingEffectProfile
    {
        public int Effect { get; set; } = 4;
        public int Scheme { get; set; } = 0;
        public int Themes { get; set; } = 0;
        public int Speed { get; set; } = 1;
        public int Direction { get; set; } = 0;
        public int Size { get; set; } = 1;
        public List<RgbColor> Colors { get; set; } = new List<RgbColor>();
        public bool SaveToFlash { get; set; }
    }

    internal sealed class KeyboardLightingProfile
    {
        public LightingMode Mode { get; set; } = LightingMode.Static;
        public KeyboardControlKind ActiveControl { get; set; } = KeyboardControlKind.PerKey;
        public ZoneLightingProtocol ZoneProtocol { get; set; } = ZoneLightingProtocol.BasicFourZone;
        public int Brightness { get; set; } = 100;
        public int ZoneBrightness { get; set; } = 100;
        public string LayoutId { get; set; } = string.Empty;
        public Dictionary<string, RgbColor> StaticColors { get; set; } = new Dictionary<string, RgbColor>(StringComparer.Ordinal);
        public List<RgbColor> ZoneColors { get; set; } = new List<RgbColor>();
        public LightingEffectProfile Animation { get; set; } = new LightingEffectProfile();
        public bool SaveStaticToFlash { get; set; }
    }

    internal sealed class LightBarLightingProfile
    {
        public bool Present { get; set; }
        public bool Enabled { get; set; }
        public bool SyncWithKeyboard { get; set; }
        public ZoneLightingProtocol ZoneProtocol { get; set; } = ZoneLightingProtocol.Dojo;
        public LightingMode Mode { get; set; } = LightingMode.Off;
        public int Brightness { get; set; } = 100;
        public List<RgbColor> ZoneColors { get; set; } = new List<RgbColor>();
        public LightingEffectProfile Animation { get; set; } = new LightingEffectProfile();
    }

    internal sealed class AudioLightingSettings
    {
        public string SourceType { get; set; } = "Loopback";
        public string OutputDeviceId { get; set; } = string.Empty;
        public int RefreshMs { get; set; } = 200;
        public double Threshold { get; set; } = 0.015;
        public double Gain { get; set; } = 4.0;
        public double SilenceFalloff { get; set; } = 0.82;
        public int LowFrequencyHz { get; set; } = 220;
        public List<RgbColor> Colors { get; set; } = new List<RgbColor>
        {
            new RgbColor(255, 0, 0),
            new RgbColor(0, 64, 255)
        };
    }

    internal sealed class LightingStartupSettings
    {
        public StartupPolicy Policy { get; set; } = StartupPolicy.Restore;
        public bool AutoRestore { get; set; } = true;
        public bool LaunchWithWindows { get; set; }
        public bool MinimizeOnStart { get; set; } = true;
    }

    internal sealed class LightingDeviceSelector
    {
        public DeviceClass DeviceClass { get; set; } = DeviceClass.Notebook;
        public string DeviceType { get; set; } = string.Empty;
        public string SSID { get; set; } = "*";
        public string Cycle { get; set; } = "*";
        public string LayoutId { get; set; } = string.Empty;
        public int VendorId { get; set; }
        public int ProductId { get; set; }
        public string InterfaceId { get; set; } = string.Empty;
    }

    internal sealed class LightingProfile
    {
        public const int CurrentSchemaVersion = 1;
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Name { get; set; } = "默认";
        public LightingDeviceSelector Device { get; set; } = new LightingDeviceSelector();
        public LightingStartupSettings Startup { get; set; } = new LightingStartupSettings();
        public OwnershipMode Ownership { get; set; } = OwnershipMode.OnlyLocal;
        public bool SkipLightingRestore { get; set; } = true;
        public KeyboardLightingProfile Keyboard { get; set; } = new KeyboardLightingProfile();
        public LightBarLightingProfile LightBar { get; set; } = new LightBarLightingProfile();
        public AudioLightingSettings Audio { get; set; } = new AudioLightingSettings();
    }

    internal sealed class LightingResult
    {
        private LightingResult(bool success, string message, bool cancelled)
        {
            Success = success;
            Message = message;
            Cancelled = cancelled;
        }

        public bool Success { get; private set; }
        public bool Cancelled { get; private set; }
        public string Message { get; private set; }

        public static LightingResult Ok(string message)
        {
            return new LightingResult(true, message, false);
        }

        public static LightingResult Fail(string message)
        {
            return new LightingResult(false, message, false);
        }

        public static LightingResult Cancel(string message = "操作已取消。")
        {
            return new LightingResult(false, message, true);
        }
    }

    internal sealed class AudioLevelFrame
    {
        public AudioLevelFrame(long sequence, DateTime timestampUtc, double low, double high)
        {
            Sequence = sequence;
            TimestampUtc = timestampUtc;
            Low = low;
            High = high;
        }

        public long Sequence { get; private set; }
        public DateTime TimestampUtc { get; private set; }
        public double Low { get; private set; }
        public double High { get; private set; }
    }
}
