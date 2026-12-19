using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;

namespace OmenSuperHub.App.Lighting
{
    internal static class KeyboardLayoutCatalog
    {
        private const string ResourcePrefix = "OmenSuperHub.App.Lighting.Layouts.";
        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<string, KeyboardLayout> Cache = new Dictionary<string, KeyboardLayout>(StringComparer.Ordinal);

        public static KeyboardLayout Resolve(string deviceType, string cycle, int keyboardLanguage)
        {
            string resourceName = GetResourceName(deviceType, cycle, keyboardLanguage);
            if (resourceName == null)
                return null;

            string language = resourceName.IndexOf("JPData", StringComparison.Ordinal) >= 0 ? "JP" :
                resourceName.IndexOf("UKData", StringComparison.Ordinal) >= 0 ? "UK" : "Global";
            string layoutId = Path.GetFileNameWithoutExtension(resourceName);
            string cacheKey = deviceType + ":" + layoutId;
            lock (SyncRoot)
            {
                KeyboardLayout cached;
                if (Cache.TryGetValue(cacheKey, out cached))
                    return Clone(cached);

                KeyboardLayout loaded = Load(resourceName, deviceType, cycle, language);
                bool clippedNullRange = false;
                foreach (Int32Range range in GetNullRanges(deviceType, cycle, language))
                {
                    if (range.Start >= loaded.PacketLength)
                    {
                        clippedNullRange = true;
                        continue;
                    }
                    int end = Math.Min(range.EndExclusive, loaded.PacketLength);
                    clippedNullRange |= end != range.EndExclusive;
                    loaded.NullRanges.Add(new Int32Range(range.Start, end));
                }
                loaded.Validation = ValidationStatus.Verified;
                loaded.ValidationNote = clippedNullRange
                    ? "内置笔记本布局；官方空键范围存在越界尾部，已仅保留布局内范围，仍需真机验收。"
                    : "内置笔记本布局；协议映射已确认，仍需真机验收。";
                Cache.Add(cacheKey, loaded);
                return Clone(loaded);
            }
        }

        private static KeyboardLayout Load(string resourceName, string deviceType, string cycle, string language)
        {
            Assembly assembly = typeof(KeyboardLayoutCatalog).Assembly;
            using (Stream stream = assembly.GetManifestResourceStream(ResourcePrefix + resourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("找不到键盘布局资源：" + resourceName);
                using (StreamReader reader = new StreamReader(stream))
                {
                    List<string[]> rows = JsonConvert.DeserializeObject<List<string[]>>(reader.ReadToEnd());
                    if (rows == null || rows.Count == 0)
                        throw new InvalidOperationException("键盘布局为空：" + resourceName);

                    KeyboardLayout layout = new KeyboardLayout
                    {
                        LayoutId = Path.GetFileNameWithoutExtension(resourceName),
                        DeviceType = deviceType,
                        Cycle = cycle,
                        Language = language,
                        // 官方 Modena SetKeyColor 在 112 个键槽后固定追加 20 个零字节。
                        PacketLength = string.Equals(deviceType, "Modena", StringComparison.OrdinalIgnoreCase)
                            ? rows.Count + 20
                            : rows.Count
                    };
                    for (int i = 0; i < rows.Count; i++)
                    {
                        string[] row = rows[i];
                        if (row.Length < 5)
                            throw new InvalidOperationException("键盘布局行格式不完整：" + resourceName + "[" + i + "]");
                        layout.Keys.Add(new KeyboardKey
                        {
                            Index = i,
                            X = ParseFloat(row[0]),
                            Y = ParseFloat(row[1]),
                            Width = ParseFloat(row[2]),
                            Height = ParseFloat(row[3]),
                            Name = row[4] ?? string.Empty
                        });
                    }
                    return layout;
                }
            }
        }

        private static float ParseFloat(string value)
        {
            return float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string GetResourceName(string deviceType, string cycle, int keyboardLanguage)
        {
            switch (deviceType)
            {
                case "Dojo":
                case "Vibrance":
                    bool after26 = IsAfter26C1(cycle);
                    // McuSDK2.KeyboardLanguage.LANGUAGE_JAPANESE = 19。
                    bool japanese = keyboardLanguage == 19;
                    if (japanese)
                        return after26 ? "DojoKBKeysJPData26C1.json" : "DojoKBKeysJPData.json";
                    return after26 ? "DojoKBKeysGlobalData26C1.json" : "DojoKBKeysGlobalData.json";
                case "Starmade":
                    return "StarmadeKBKeysGlobalData.json";
                case "Modena":
                    // McuSDK2.KeyboardLanguage.LANGUAGE_UK_ENGLISH = 8。
                    return keyboardLanguage == 8 ? "ModenaKBKeysUKData.json" : "ModenaKBKeysGlobalData.json";
                case "Ralph":
                    return "RalphKBKeysGlobalData.json";
                case "Cybug":
                    return "CybugKBKeysGlobalData.json";
                case "Brunobear":
                    return "BrunobearKBKeysGlobalData.json";
                case "Quaker":
                    return "QuakerKBKeysGlobalData.json";
                case "Hendricks":
                    return "HendricksKBKeysGlobalData.json";
                case "Voco":
                    return "VocoKBKeysGlobalData.json";
                default:
                    return null;
            }
        }

        private static IEnumerable<Int32Range> GetNullRanges(string deviceType, string cycle, string language)
        {
            switch (deviceType)
            {
                case "Dojo":
                case "Vibrance":
                    if (!IsAfter26C1(cycle))
                        return Ranges(new[] { 176, 180 });
                    if (language == "JP")
                        return Ranges(new[] { 174, 177, 179, 180 });
                    return Ranges(new[] { 137, 139, 146, 147 });
                case "Cybug":
                    return Ranges(new[] { 39, 42, 47, 60, 102, 107, 108, 120, 141, 143, 149, 150, 161, 163 });
                case "Voco":
                    return Ranges(new[] { 57, 58, 90, 103, 104, 120 });
                case "Starmade":
                    // 官方 StarmadeKBLightingModel.SetKeyColor 对这些槽位显式调用 SetNullBytesTo0。
                    return Ranges(new[] { 39, 42, 46, 61, 104, 121, 155, 157, 160, 163 });
                case "Ralph":
                case "Hendricks":
                case "Brunobear":
                case "Quaker":
                    return Ranges(new[] { 39, 41, 46, 60, 104, 120, 155, 156, 160, 162 });
                default:
                    return Enumerable.Empty<Int32Range>();
            }
        }

        private static IEnumerable<Int32Range> Ranges(int[] boundaries)
        {
            if (boundaries.Length % 2 != 0)
                throw new ArgumentException("空键范围必须成对定义。", "boundaries");
            for (int i = 0; i < boundaries.Length; i += 2)
                yield return new Int32Range(boundaries[i], boundaries[i + 1]);
        }

        private static bool IsAfter26C1(string cycle)
        {
            if (string.IsNullOrEmpty(cycle))
                return false;
            string digits = new string(cycle.TakeWhile(char.IsDigit).ToArray());
            int value;
            return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 260;
        }

        public static KeyboardLayout CreateSlotLayout(string deviceType, int slotCount)
        {
            if (string.IsNullOrWhiteSpace(deviceType))
                throw new ArgumentException("机型不能为空。", "deviceType");
            if (slotCount <= 0 || slotCount > 512)
                throw new ArgumentOutOfRangeException("slotCount", "MCU 灯控槽位数必须位于 1～512。");

            var layout = new KeyboardLayout
            {
                LayoutId = deviceType + "-slots-" + slotCount,
                DeviceType = deviceType,
                Cycle = "*",
                Language = "SlotMap",
                PacketLength = slotCount,
                Validation = ValidationStatus.SlotMapped,
                ValidationNote = "槽位数来自已验证机型目录；编辑器按协议槽位排列，不代表未验证的物理键位。"
            };
            const int columns = 16;
            for (int i = 0; i < slotCount; i++)
            {
                layout.Keys.Add(new KeyboardKey
                {
                    Index = i,
                    Name = "KeySlot" + i.ToString("000", CultureInfo.InvariantCulture),
                    X = i % columns,
                    Y = i / columns,
                    Width = 1,
                    Height = 1
                });
            }
            return layout;
        }

        private static KeyboardLayout Clone(KeyboardLayout source)
        {
            return new KeyboardLayout
            {
                LayoutId = source.LayoutId,
                DeviceType = source.DeviceType,
                Cycle = source.Cycle,
                Language = source.Language,
                PacketLength = source.PacketLength,
                Validation = source.Validation,
                ValidationNote = source.ValidationNote,
                Keys = source.Keys.Select(k => new KeyboardKey
                {
                    Index = k.Index,
                    Name = k.Name,
                    X = k.X,
                    Y = k.Y,
                    Width = k.Width,
                    Height = k.Height
                }).ToList(),
                NullRanges = source.NullRanges.Select(r => new Int32Range(r.Start, r.EndExclusive)).ToList()
            };
        }
    }
}
