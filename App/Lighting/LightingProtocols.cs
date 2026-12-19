using System;
using System.Collections.Generic;
using System.Linq;
using OfficialMcuEffect = Hp.Bridge.Client.SDKs.McuSDK2.General.Enums.Lighting.LightingEffectType;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class RgbChannels
    {
        public RgbChannels(int length)
        {
            Red = new byte[length];
            Green = new byte[length];
            Blue = new byte[length];
        }

        public byte[] Red { get; private set; }
        public byte[] Green { get; private set; }
        public byte[] Blue { get; private set; }
        public int Length { get { return Red.Length; } }
    }

    internal static class BasicFourZoneProtocol
    {
        public const int StaticColorReportLength = 37;

        public static RgbColor[] ParseStaticColors(byte[] report)
        {
            if (report == null)
                throw new ArgumentNullException("report");
            if (report.Length < StaticColorReportLength)
                throw new InvalidOperationException(
                    string.Format("BIOS 静态颜色返回长度不足：期望至少 {0} 字节，实际 {1} 字节。", StaticColorReportLength, report.Length));

            RgbColor[] colors = new RgbColor[4];
            for (int i = 0; i < 4; i++)
            {
                int offset = 25 + (i * 3);
                colors[i] = new RgbColor(report[offset], report[offset + 1], report[offset + 2]);
            }
            return colors;
        }

        public static byte[] BuildAnimationData(byte effect, int speedIndex, IList<RgbColor> colors, byte brightness)
        {
            if (effect != 1 && effect != 2)
                throw new ArgumentOutOfRangeException("effect", "BasicFourZone 仅支持呼吸和颜色循环。");
            if (speedIndex < 0 || speedIndex > 2)
                throw new ArgumentOutOfRangeException("speedIndex");
            if (colors == null || colors.Count == 0)
                throw new ArgumentException("动画至少需要一种颜色。", "colors");

            byte[] intervals = { 10, 5, 2 };
            byte[] data = new byte[5 + colors.Count * 3];
            data[1] = effect;
            data[2] = intervals[speedIndex];
            data[3] = brightness;
            data[4] = (byte)colors.Count;
            for (int i = 0; i < colors.Count; i++)
            {
                int offset = 5 + i * 3;
                data[offset] = colors[i].R;
                data[offset + 1] = colors[i].G;
                data[offset + 2] = colors[i].B;
            }
            return data;
        }
    }

    internal static class DojoProtocol
    {
        // OCC AnimationDirection.LEFT=4、RIGHT=8；菜单索引 0/1 分别为左/右。
        public const byte LeftToRight = 0x04;
        public const byte RightToLeft = 0x08;

        public static byte MapDirection(int directionIndex)
        {
            switch (directionIndex)
            {
                case 0:
                    return LeftToRight;
                case 1:
                    return RightToLeft;
                default:
                    throw new ArgumentOutOfRangeException("directionIndex");
            }
        }

        public static byte[] BuildStaticData(IList<RgbColor> zoneColors, int brightness, byte target)
        {
            if (zoneColors == null)
                throw new ArgumentNullException("zoneColors");
            if (zoneColors.Count != 4)
                throw new ArgumentException("Dojo 静态灯效必须提供四个区域颜色。", "zoneColors");
            if (brightness < 0 || brightness > 255)
                throw new ArgumentOutOfRangeException("brightness", "Dojo 分区亮度必须为 0～255。");
            ValidateTarget(target);

            byte[] data = new byte[128];
            data[0] = target;
            data[1] = 0;
            data[3] = (byte)brightness;
            data[6] = 4;
            for (int i = 0; i < 4; i++)
            {
                int offset = 7 + (i * 3);
                data[offset] = zoneColors[i].R;
                data[offset + 1] = zoneColors[i].G;
                data[offset + 2] = zoneColors[i].B;
            }
            return data;
        }

        public static byte[] BuildAnimationData(byte effect, int speedIndex, int directionIndex, int themeIndex,
            IList<RgbColor> colors, int brightness, byte target, int highLevel = 0, int lowLevel = 0)
        {
            if (speedIndex < 0 || speedIndex > 2)
                throw new ArgumentOutOfRangeException("speedIndex");
            if (themeIndex < 0 || themeIndex > 4)
                throw new ArgumentOutOfRangeException("themeIndex");
            if (brightness < 0 || brightness > 255)
                throw new ArgumentOutOfRangeException("brightness", "Dojo 分区亮度必须为 0～255。");
            if (highLevel < 0 || highLevel > 100 || lowLevel < 0 || lowLevel > 100)
                throw new ArgumentOutOfRangeException("highLevel", "音频能量必须为 0～100。");
            ValidateTarget(target);

            byte[] data = new byte[128];
            data[0] = target;
            data[1] = effect;
            data[2] = (byte)((speedIndex & 0x03) | MapDirection(directionIndex) | ((themeIndex + 1) << 4));
            data[3] = (byte)brightness;
            // OCC Audio Pulse：tribe=高频（内环），bass=低频（外环）。
            data[4] = (byte)highLevel;
            data[5] = (byte)lowLevel;
            if (themeIndex == 4)
            {
                if (colors == null || colors.Count == 0)
                    throw new ArgumentException("自定义主题至少需要一种颜色。", "colors");
                int count = Math.Min(colors.Count, 4);
                data[6] = (byte)count;
                for (int i = 0; i < count; i++)
                {
                    int offset = 7 + i * 3;
                    data[offset] = colors[i].R;
                    data[offset + 1] = colors[i].G;
                    data[offset + 2] = colors[i].B;
                }
            }
            return data;
        }

        private static void ValidateTarget(byte target)
        {
            if (target != 0 && target != 1)
                throw new ArgumentOutOfRangeException("target", "Dojo 目标仅允许灯条 0 或键盘 1。");
        }
    }

    internal static class PerKeyPacketBuilder
    {
        public static RgbChannels Build(KeyboardLayout layout, IDictionary<string, RgbColor> colors, RgbColor defaultColor)
        {
            if (layout == null)
                throw new ArgumentNullException("layout");
            if (!layout.IsWritable)
                throw new InvalidOperationException("键盘布局未验证或数据不完整，禁止生成硬件写入数据。");
            if (colors == null)
                throw new ArgumentNullException("colors");
            if (layout.PacketLength < layout.Keys.Count)
                throw new InvalidOperationException("布局键位数超过协议长度。");

            HashSet<string> knownKeys = new HashSet<string>(layout.UniqueKeyNames(), StringComparer.Ordinal);
            string unknown = colors.Keys.FirstOrDefault(k => !knownKeys.Contains(k));
            if (unknown != null)
                throw new InvalidOperationException("配置包含当前布局不存在的键位：" + unknown);

            RgbChannels channels = new RgbChannels(layout.PacketLength);
            foreach (KeyboardKey key in layout.Keys)
            {
                if (key.Index < 0 || key.Index >= layout.PacketLength)
                    throw new InvalidOperationException("键位索引越界：" + key.Index);

                RgbColor color = defaultColor;
                if (!string.IsNullOrEmpty(key.Name) && colors.TryGetValue(key.Name, out color) == false)
                    color = defaultColor;
                channels.Red[key.Index] = color.R;
                channels.Green[key.Index] = color.G;
                channels.Blue[key.Index] = color.B;
            }

            for (int i = 0; i < layout.Keys.Count; i++)
            {
                if (layout.Keys[i].Index != i)
                    throw new InvalidOperationException("布局必须按协议字节顺序定义连续索引。");
            }

            foreach (Int32Range range in layout.NullRanges)
            {
                if (range.Start < 0 || range.EndExclusive < range.Start || range.EndExclusive > layout.PacketLength)
                    throw new InvalidOperationException("空键范围越界。");
                for (int i = range.Start; i < range.EndExclusive; i++)
                {
                    channels.Red[i] = 0;
                    channels.Green[i] = 0;
                    channels.Blue[i] = 0;
                }
            }
            return channels;
        }
    }

    internal static class McuLightingEffects
    {
        public const int Off = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_OFF;
        public const int Static = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_STEADY;
        public const int Breathing = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_BREATHING;
        public const int Blinking = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_BLINKING;
        public const int ColorCycle = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_COLOR_LOOP;
        public const int StaticShuffle = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_STATIC_SHUFFLE;
        public const int Starlight = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_SPARKLE;
        public const int Ghosting = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_GHOSTING;
        public const int Ripple = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_RIPPLE;
        public const int Wave = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_WAVE;
        public const int LineStreak = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_LINE_STREAK;
        public const int Raindrop = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_RAINDROP;
        public const int OmenX = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_OMEN_X;
        public const int AudioPulse = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_AUDIO_PULSE;
        public const int Confetti = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_CONFETTI;
        public const int Sun = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_SUN;
        public const int Swipe = (int)OfficialMcuEffect.LIGHTING_EFFECT_TYPE_SWIPE;

        public static readonly int[] KeyboardEffects =
        {
            Breathing, Blinking, ColorCycle, StaticShuffle, Starlight, Ghosting, Ripple,
            Wave, LineStreak, Raindrop, OmenX, AudioPulse, Confetti, Sun, Swipe
        };

        private static readonly IReadOnlyList<int> AllPerKeyAnimations = Array.AsReadOnly(
            KeyboardEffects.Where(effect => effect != AudioPulse).ToArray());
        private static readonly IReadOnlyList<int> StarmadePerKeyAnimations = Array.AsReadOnly(new[]
        {
            ColorCycle, Starlight, Breathing, Ghosting, Ripple, Wave, OmenX, Raindrop,
            Confetti, Sun, Swipe
        });
        private static readonly IReadOnlyList<int> ModenaPerKeyAnimations = Array.AsReadOnly(new[]
        {
            ColorCycle, Starlight, Breathing, Ghosting, Ripple, Wave, OmenX, Raindrop
        });

        // Starmade/Modena 官方 EffectCommandTable 均包含 Audio Pulse；它由独立实时音频入口驱动。
        public static IReadOnlyList<int> GetPerKeyAnimationEffects(string deviceType)
        {
            if (string.Equals(deviceType, "Starmade", StringComparison.OrdinalIgnoreCase))
                return StarmadePerKeyAnimations;
            if (string.Equals(deviceType, "Modena", StringComparison.OrdinalIgnoreCase))
                return ModenaPerKeyAnimations;
            return AllPerKeyAnimations;
        }

        public static bool SupportsPerKeyEffect(string deviceType, int effect)
        {
            return effect == AudioPulse || GetPerKeyAnimationEffects(deviceType).Contains(effect);
        }

        public static bool UsesOfficialDraxProtocol(string deviceType)
        {
            return string.Equals(deviceType, "Starmade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(deviceType, "Modena", StringComparison.OrdinalIgnoreCase);
        }

        public static bool ShouldPersistAnimationToFlash(string deviceType, bool saveToFlash)
        {
            return saveToFlash || UsesOfficialDraxProtocol(deviceType);
        }

        public static int MapPerKeyEffect(string deviceType, int effect)
        {
            // 仓库保存的是 MCU 硬件效果 ID。官方 Drax 辅助表把 UI 枚举映射到同一组
            // 硬件 ID：Ripple=9、Wave=10、OMEN X=13、Raindrop=12，不能再交换或改名。
            return effect;
        }
    }

    internal static class LightingEffectValidator
    {
        private static readonly HashSet<int> SupportedEffects = new HashSet<int>
        {
            1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17
        };

        public static void Validate(LightingEffectProfile effect)
        {
            if (effect == null)
                throw new ArgumentNullException("effect");
            if (!SupportedEffects.Contains(effect.Effect))
                throw new InvalidOperationException("当前适配器不支持效果 ID " + effect.Effect + "。");
            if (effect.Speed < 0 || effect.Speed > 2)
                throw new InvalidOperationException("灯效速度必须为 0～2。");
            if (effect.Direction < 0 || effect.Direction > 7)
                throw new InvalidOperationException("灯效方向必须为 0～7。");
            if (effect.Size < 0 || effect.Size > 2)
                throw new InvalidOperationException("灯效范围必须为 0～2。");
            if (effect.Scheme < 0 || effect.Scheme > 1)
                throw new InvalidOperationException("颜色方案必须为内置或自定义。");
            if (effect.Colors == null || effect.Colors.Count > 7)
                throw new InvalidOperationException("自定义颜色数量必须为 0～7。");
        }
    }
}
