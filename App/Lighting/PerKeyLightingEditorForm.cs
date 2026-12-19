using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class PerKeyLightingEditorForm : Form
    {
        private readonly NotebookLightingRuntime runtime;
        private readonly PerKeyCanvas canvas;
        private readonly CheckBox flashCheck;
        private readonly Label selectedColorLabel;
        private readonly Panel selectedColorSwatch;
        private readonly ToolStripStatusLabel statusLabel;
        private readonly List<Button> colorButtons = new List<Button>();
        private RgbColor selectedColor = new RgbColor(255, 64, 64);

        internal RgbColor SelectedColor { get { return selectedColor; } }

        public PerKeyLightingEditorForm(NotebookLightingRuntime runtime)
        {
            this.runtime = runtime ?? throw new ArgumentNullException("runtime");
            Text = "Light Studio Lite  ·  " + runtime.Device.DeviceType + "  ·  " + runtime.Layout.LayoutId;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1180, 800);
            MinimumSize = new Size(1020, 720);
            BackColor = Color.FromArgb(244, 246, 250);
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.Dpi;

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14, 10, 14, 8),
                ColumnCount = 1,
                RowCount = 4,
                BackColor = BackColor
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 88F));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 110F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
            Controls.Add(root);

            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            header.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.Controls.Add(header, 0, 0);
            var title = new Label
            {
                Dock = DockStyle.Fill,
                Text = runtime.Device.Product + "  |  " + runtime.Layout.UniqueKeyNames().Count() +
                    (runtime.IsGenericSlotLayout ? " 个可编辑槽位" : " 个可编辑键") + "  |  " + runtime.Layout.PacketLength + " 个灯控槽位",
                Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(35, 40, 55),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            header.Controls.Add(title, 0, 0);

            var colorBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                AutoScroll = false,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = Padding.Empty,
                Padding = new Padding(0, 3, 0, 0)
            };
            header.Controls.Add(colorBar, 0, 1);
            colorBar.Controls.Add(new Label
            {
                Text = "当前颜色",
                AutoSize = true,
                Margin = new Padding(0, 8, 10, 0),
                ForeColor = Color.FromArgb(80, 86, 102)
            });
            RgbColor[] presets =
            {
                new RgbColor(255, 64, 64), new RgbColor(255, 156, 40), new RgbColor(255, 220, 55),
                new RgbColor(54, 214, 112), new RgbColor(40, 202, 220), new RgbColor(55, 112, 255),
                new RgbColor(145, 82, 255), new RgbColor(242, 70, 174), new RgbColor(245, 245, 245), RgbColor.Black
            };
            foreach (RgbColor color in presets)
            {
                RgbColor captured = color;
                var swatch = new Button
                {
                    Width = 32,
                    Height = 28,
                    Margin = new Padding(2, 2, 2, 0),
                    BackColor = color.ToGdi(),
                    FlatStyle = FlatStyle.Flat,
                    TabStop = false,
                    Cursor = Cursors.Hand,
                    AccessibleName = "选择颜色 " + color
                };
                swatch.Tag = OmenSuperHub.AppTheme.PreserveColorsTag;
                swatch.FlatAppearance.BorderSize = 0;
                swatch.Paint += (sender, args) =>
                {
                    bool selected = selectedColor == captured;
                    using (Pen pen = new Pen(selected ? Color.FromArgb(35, 80, 220) : Color.FromArgb(115, 120, 132), selected ? 3F : 1F))
                        args.Graphics.DrawRectangle(pen, selected ? 2 : 1, selected ? 2 : 1,
                            swatch.ClientRectangle.Width - (selected ? 5 : 3), swatch.ClientRectangle.Height - (selected ? 5 : 3));
                };
                swatch.Click += (sender, args) => SetSelectedColor(captured);
                colorButtons.Add(swatch);
                colorBar.Controls.Add(swatch);
            }

            var customButton = CreateButton("自定义颜色…", 122, false);
            customButton.Margin = new Padding(8, 2, 8, 0);
            customButton.Click += (sender, args) =>
            {
                using (var dialog = new ColorDialog { FullOpen = true, Color = selectedColor.ToGdi() })
                {
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                        SetSelectedColor(new RgbColor(dialog.Color.R, dialog.Color.G, dialog.Color.B));
                }
            };
            colorBar.Controls.Add(customButton);
            selectedColorSwatch = new Panel
            {
                Width = 34,
                Height = 26,
                Margin = new Padding(2, 3, 7, 0),
                BackColor = selectedColor.ToGdi()
            };
            selectedColorSwatch.Tag = OmenSuperHub.AppTheme.PreserveColorsTag;
            selectedColorSwatch.Paint += (sender, args) =>
            {
                using (Pen pen = new Pen(Color.FromArgb(110, 116, 130)))
                    args.Graphics.DrawRectangle(pen, 0, 0, selectedColorSwatch.Width - 1, selectedColorSwatch.Height - 1);
            };
            colorBar.Controls.Add(selectedColorSwatch);
            selectedColorLabel = new Label
            {
                AutoSize = true,
                Text = selectedColor.ToString(),
                Margin = new Padding(0, 7, 0, 0),
                Font = new Font("Consolas", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(55, 62, 80)
            };
            colorBar.Controls.Add(selectedColorLabel);

            canvas = new PerKeyCanvas(runtime.Layout, runtime.Profile.Keyboard.StaticColors) { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 8) };
            canvas.Tag = OmenSuperHub.AppTheme.PreserveColorsTag;
            root.Controls.Add(canvas, 0, 1);

            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 52F));
            footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 52F));
            root.Controls.Add(footer, 0, 2);
            var editActions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = false, Margin = Padding.Empty };
            var applyActions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = false, Margin = Padding.Empty };
            footer.Controls.Add(editActions, 0, 0);
            footer.Controls.Add(applyActions, 0, 1);

            var fillButton = CreateButton("全键盘填色", 124, false);
            fillButton.Click += (sender, args) => { canvas.FillAll(selectedColor); SetStatus("已用当前颜色填充全部键位，尚未写入硬件。"); };
            editActions.Controls.Add(fillButton);
            var clearButton = CreateButton("全部清除", 108, false);
            clearButton.Click += (sender, args) => { canvas.ClearAll(); SetStatus("已清空画布，尚未写入硬件。"); };
            editActions.Controls.Add(clearButton);
            var importButton = CreateButton("导入配置…", 116, false);
            importButton.Click += async (sender, args) => await Import();
            editActions.Controls.Add(importButton);
            var exportButton = CreateButton("导出配置…", 116, false);
            exportButton.Click += (sender, args) => Export();
            editActions.Controls.Add(exportButton);
            editActions.Controls.Add(new Label
            {
                Text = "左键填色  ·  右键清黑  ·  预览不写 Flash",
                AutoSize = true,
                Margin = new Padding(18, 12, 0, 0),
                ForeColor = Color.FromArgb(98, 104, 120)
            });

            flashCheck = new CheckBox
            {
                Text = "应用并保存时写入 Flash",
                AutoSize = true,
                Checked = runtime.Profile.Keyboard.SaveStaticToFlash,
                Margin = new Padding(2, 11, 24, 0),
                ForeColor = Color.FromArgb(80, 86, 102)
            };
            applyActions.Controls.Add(flashCheck);
            var previewButton = CreateButton("预览", 88, true);
            previewButton.Click += async (sender, args) => await Preview();
            applyActions.Controls.Add(previewButton);
            var saveButton = CreateButton("应用并保存", 132, true);
            saveButton.Click += async (sender, args) => await Persist();
            applyActions.Controls.Add(saveButton);
            var closeButton = CreateButton("关闭", 78, false);
            closeButton.Click += (sender, args) => Close();
            applyActions.Controls.Add(closeButton);

            var statusStrip = new StatusStrip
            {
                Dock = DockStyle.Fill,
                SizingGrip = false,
                BackColor = Color.FromArgb(235, 238, 245),
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            statusLabel = new ToolStripStatusLabel
            {
                Spring = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "配置：" + runtime.ProfilePath,
                ForeColor = Color.FromArgb(86, 92, 108)
            };
            statusStrip.Items.Add(statusLabel);
            root.Controls.Add(statusStrip, 0, 3);
            OmenSuperHub.AppTheme.Apply(this);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Rectangle workingArea = Screen.FromControl(this).WorkingArea;
            int maxWidth = Math.Max(640, workingArea.Width - 40);
            int maxHeight = Math.Max(480, workingArea.Height - 40);
            if (Width > maxWidth || Height > maxHeight)
            {
                MinimumSize = new Size(Math.Min(MinimumSize.Width, maxWidth), Math.Min(MinimumSize.Height, maxHeight));
                Size = new Size(Math.Min(Width, maxWidth), Math.Min(Height, maxHeight));
                canvas.Invalidate();
            }
            Location = new Point(workingArea.X + ((workingArea.Width - Width) / 2),
                workingArea.Y + ((workingArea.Height - Height) / 2));
        }

        internal static Button CreateButton(string text, int width, bool primary)
        {
            var font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            Size textSize = TextRenderer.MeasureText(text, font, new Size(width - 20, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int height = Math.Max(40, textSize.Height + 14);
            var button = new Button
            {
                Text = text,
                Font = font,
                Width = width,
                Height = height,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowOnly,
                MinimumSize = new Size(width, height),
                Padding = new Padding(8, 3, 8, 3),
                Margin = new Padding(0, 3, 8, 0),
                FlatStyle = FlatStyle.Flat,
                BackColor = primary ? Color.FromArgb(52, 103, 220) : Color.White,
                ForeColor = primary ? Color.White : Color.FromArgb(48, 55, 72),
                Cursor = Cursors.Hand
            };
            button.FlatAppearance.BorderColor = primary ? Color.FromArgb(52, 103, 220) : Color.FromArgb(195, 200, 212);
            button.FlatAppearance.BorderSize = 1;
            if (primary) button.Tag = OmenSuperHub.AppTheme.PreserveColorsTag;
            return button;
        }

        private void SetSelectedColor(RgbColor color)
        {
            selectedColor = color;
            selectedColorSwatch.BackColor = color.ToGdi();
            selectedColorLabel.Text = color.ToString();
            foreach (Button button in colorButtons)
                button.Invalidate();
        }

        private void SetStatus(string text)
        {
            statusLabel.Text = text;
        }

        private async Task Preview()
        {
            SetStatus("正在预览；预览不会写入 Flash…");
            LightingResult result = await runtime.ApplyStaticColorsAsync(canvas.Colors, runtime.Profile.Keyboard.Brightness, false, false);
            SetStatus(result.Message);
            if (!result.Success)
                MessageBox.Show(this, result.Message, "预览失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private async Task Persist()
        {
            runtime.Profile.Keyboard.StaticColors = canvas.Colors;
            runtime.Profile.Keyboard.SaveStaticToFlash = flashCheck.Checked;
            LightingResult saved = runtime.SaveProfile();
            if (!saved.Success)
            {
                SetStatus(saved.Message);
                return;
            }
            SetStatus("正在应用静态逐键颜色…");
            LightingResult result = await runtime.ApplyStaticColorsAsync(canvas.Colors, runtime.Profile.Keyboard.Brightness, flashCheck.Checked);
            SetStatus(result.Message);
            if (!result.Success)
                MessageBox.Show(this, result.Message, "应用失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void Export()
        {
            runtime.Profile.Keyboard.StaticColors = canvas.Colors;
            using (var dialog = new SaveFileDialog { Filter = "OmenSuperHub 灯效配置|*.json", FileName = "LightStudioLite.json" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;
                LightingResult result = runtime.ExportProfile(dialog.FileName);
                SetStatus(result.Message);
            }
        }

        private async Task Import()
        {
            using (var dialog = new OpenFileDialog { Filter = "OmenSuperHub 灯效配置|*.json" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;
                LightingResult result = await runtime.ImportProfileAsync(dialog.FileName);
                if (result.Success)
                {
                    canvas.Colors = runtime.Profile.Keyboard.StaticColors;
                    flashCheck.Checked = runtime.Profile.Keyboard.SaveStaticToFlash;
                }
                SetStatus(result.Message);
            }
        }
    }

    internal sealed class PerKeyCanvas : Control
    {
        private readonly KeyboardLayout layout;
        private readonly ToolTip tooltip = new ToolTip();
        private Dictionary<string, RgbColor> colors;
        private KeyboardKey hoverKey;

        public PerKeyCanvas(KeyboardLayout layout, IDictionary<string, RgbColor> colors)
        {
            this.layout = layout ?? throw new ArgumentNullException("layout");
            this.colors = CloneColors(colors);
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.FromArgb(20, 24, 34);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            tooltip.AutoPopDelay = 5000;
        }

        public Dictionary<string, RgbColor> Colors
        {
            get { return CloneColors(colors); }
            set { colors = CloneColors(value); Invalidate(); }
        }

        public void SetKey(string name, RgbColor color)
        {
            if (string.IsNullOrEmpty(name))
                return;
            colors[name] = color;
            Invalidate();
        }

        public void FillAll(RgbColor color)
        {
            foreach (string name in layout.UniqueKeyNames())
                colors[name] = color;
            Invalidate();
        }

        public void ClearAll()
        {
            foreach (string name in layout.UniqueKeyNames())
                colors[name] = RgbColor.Black;
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            KeyboardKey key = GetKeyAt(e.Location);
            if (key == null || string.IsNullOrEmpty(key.Name) || !(FindForm() is PerKeyLightingEditorForm))
                return;
            RgbColor color = e.Button == MouseButtons.Right
                ? RgbColor.Black
                : GetSelectedColorFromParent();
            if (color != null)
                SetKey(key.Name, color);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            KeyboardKey key = GetKeyAt(e.Location);
            if (ReferenceEquals(key, hoverKey))
                return;
            hoverKey = key;
            if (key != null && !string.IsNullOrEmpty(key.Name))
                tooltip.Show(FriendlyKeyName(layout, key, false) + "  ·  " + key.Name, this, e.X + 14, e.Y + 18, 4000);
            else
                tooltip.Hide(this);
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverKey = null;
            tooltip.Hide(this);
            Invalidate();
        }

        private static void CreateTransform(KeyboardLayout layout, Size clientSize,
            out float scale, out float offsetX, out float offsetY)
        {
            float minX = layout.Keys.Min(k => k.X);
            float minY = layout.Keys.Min(k => k.Y);
            float maxX = layout.Keys.Max(k => k.X + k.Width);
            float maxY = layout.Keys.Max(k => k.Y + k.Height);
            const float padding = 22F;
            float width = Math.Max(1F, maxX - minX);
            float height = Math.Max(1F, maxY - minY);
            scale = Math.Min(Math.Max(1F, clientSize.Width - (padding * 2)) / width,
                Math.Max(1F, clientSize.Height - (padding * 2)) / height);
            if (float.IsNaN(scale) || float.IsInfinity(scale) || scale <= 0F)
                scale = 0.01F;
            offsetX = ((clientSize.Width - ((maxX - minX) * scale)) / 2F) - (minX * scale);
            offsetY = ((clientSize.Height - ((maxY - minY) * scale)) / 2F) - (minY * scale);
        }

        internal static RectangleF GetKeyBounds(KeyboardLayout layout, KeyboardKey key, Size clientSize, bool visualInset)
        {
            float scale, offsetX, offsetY;
            CreateTransform(layout, clientSize, out scale, out offsetX, out offsetY);
            float x = (key.X * scale) + offsetX;
            float y = (key.Y * scale) + offsetY;
            float width = key.Width * scale;
            float height = key.Height * scale;
            return visualInset
                ? new RectangleF(x + 1F, y + 1F, Math.Max(2F, width - 2F), Math.Max(2F, height - 2F))
                : new RectangleF(x, y, width, height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            graphics.Clear(BackColor);
            if (layout.Keys.Count == 0)
                return;

            foreach (KeyboardKey key in layout.Keys.Where(k => !string.IsNullOrEmpty(k.Name)))
            {
                RectangleF bounds = GetKeyBounds(layout, key, ClientSize, true);
                RgbColor rgb = colors.TryGetValue(key.Name, out RgbColor configured) ? configured : RgbColor.Black;
                bool isBlack = rgb == RgbColor.Black;
                Color color = isBlack ? Color.FromArgb(37, 43, 56) : rgb.ToGdi();
                float radius = Math.Max(0.5F, Math.Min(7F, Math.Min(bounds.Width, bounds.Height) * 0.16F));

                if (!isBlack)
                {
                    using (GraphicsPath glow = RoundedRect(Inflate(bounds, 1.5F), radius + 1F))
                    using (Pen glowPen = new Pen(Color.FromArgb(48, color), 3F))
                        graphics.DrawPath(glowPen, glow);
                }
                using (GraphicsPath path = RoundedRect(bounds, radius))
                using (var brush = new SolidBrush(color))
                {
                    graphics.FillPath(brush, path);
                    bool hovered = ReferenceEquals(key, hoverKey);
                    Color border = hovered ? Color.White : isBlack ? Color.FromArgb(79, 87, 105) : ControlPaint.Light(color, 0.35F);
                    using (Pen pen = new Pen(border, hovered ? 2F : 1F))
                        graphics.DrawPath(pen, path);
                }

                string text = FriendlyKeyName(layout, key, true);
                float fontSize = Math.Max(6F, Math.Min(8.5F, bounds.Height * 0.18F));
                if (bounds.Width < 55F)
                    fontSize = Math.Min(fontSize, 7.5F);
                using (var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Point))
                {
                    Color textColor = isBlack ? Color.FromArgb(198, 205, 218) : GetContrastColor(color);
                    Rectangle textBounds = new Rectangle(
                        (int)Math.Floor(bounds.X + 1F), (int)Math.Floor(bounds.Y),
                        Math.Max(1, (int)Math.Ceiling(bounds.Width - 2F)), Math.Max(1, (int)Math.Ceiling(bounds.Height)));
                    TextRenderer.DrawText(graphics, text, font, textBounds, textColor,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                        TextFormatFlags.EndEllipsis);
                }
            }
        }

        private RgbColor GetSelectedColorFromParent()
        {
            return ((PerKeyLightingEditorForm)FindForm()).SelectedColor;
        }

        private KeyboardKey GetKeyAt(Point point)
        {
            if (layout.Keys.Count == 0)
                return null;
            foreach (KeyboardKey key in layout.Keys.AsEnumerable().Reverse())
            {
                if (string.IsNullOrEmpty(key.Name))
                    continue;
                RectangleF bounds = GetKeyBounds(layout, key, ClientSize, false);
                if (bounds.Contains(point))
                    return key;
            }
            return null;
        }

        internal static string FriendlyKeyName(KeyboardLayout layout, KeyboardKey key, bool shortName)
        {
            if (layout == null || key == null)
                return string.Empty;
            // 官方 Modena UK JSON 将左 Shift 的重复槽位误命名为 KeyFnLock。
            // 仅修正该布局的显示，保留协议键名和已有配置 ID。
            if (string.Equals(layout.DeviceType, "Modena", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(layout.Language, "UK", StringComparison.OrdinalIgnoreCase) &&
                key.Name == "KeyFnLock")
                return FriendlyKeyName("KeyShiftL", shortName);
            return FriendlyKeyName(key.Name, shortName);
        }

        internal static string FriendlyKeyName(string name, bool shortName)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;
            if (name.StartsWith("Key", StringComparison.Ordinal) && name.Length > 3)
                name = name.Substring(3);
            if (name.StartsWith("Slot", StringComparison.Ordinal) && name.Length == 7)
                return name.Substring(4);
            if (name.Length == 1)
                return name;
            if (name.StartsWith("Num", StringComparison.Ordinal) && name.Length == 4 && char.IsDigit(name[3]))
                return name.Substring(3);
            if (name.StartsWith("Digit", StringComparison.Ordinal))
                return name.Substring(5);
            if (name.Length == 2 && name[0] == 'F' && char.IsDigit(name[1]))
                return name;
            if (name.Length == 3 && name[0] == 'F' && char.IsDigit(name[1]) && char.IsDigit(name[2]))
                return name;

            switch (name)
            {
                case "Esc": return "Esc";
                case "Caps": return "Caps";
                case "Back": return "Back";
                case "ShiftL": return shortName ? "LShift" : "Left Shift";
                case "ShiftR": return shortName ? "RShift" : "Right Shift";
                case "CtrlL": return shortName ? "LCtrl" : "Left Ctrl";
                case "CtrlR": return shortName ? "RCtrl" : "Right Ctrl";
                case "AltL": return shortName ? "LAlt" : "Left Alt";
                case "AltR": return shortName ? "RAlt" : "Right Alt";
                case "Win": return "Win";
                case "FN":
                case "FNL":
                case "FNR": return "Fn";
                case "PrtSC": return shortName ? "Prt" : "Print Screen";
                case "Ins": return "Ins";
                case "Del": return "Del";
                case "Home": return shortName ? "Hm" : "Home";
                case "PageUp": return shortName ? "PgU" : "Page Up";
                case "PageDn": return shortName ? "PgD" : "Page Down";
                case "ArrUp":
                case "ArrUP": return "↑";
                case "ArrDown": return "↓";
                case "ArrLeft": return "←";
                case "ArrRight": return "→";
                case "Window": return "Win";
                case "Plus": return "=";
                case "Hyphen": return "-";
                case "BracketsL": return "[";
                case "BracketsR": return "]";
                case "Colon": return ";";
                case "Dot": return ".";
                case "NumPad": return shortName ? "Num" : "Num Lock";
                case "NumPlus": return "+";
                case "NumDash": return "-";
                case "NumStar": return "*";
                case "NumSlash": return "/";
                case "NumDel": return ".";
                case "NumEnter": return shortName ? "Ent" : "Numpad Enter";
                case "Omen": return shortName ? "OM" : "OMEN";
                case "Calc": return "Calc";
                case "Setting": return shortName ? "Set" : "Setting";
                case "Copliot": return shortName ? "Cop" : "Copilot";
                case "Power": return shortName ? "Pwr" : "Power";
                case "Space": return "Space";
                case "Star": return "*";
                case "At": return "@";
                case "Yen": return "¥";
                case "JPFull": return shortName ? "全/半" : "Japanese Full/Half Width";
                case "JPSomeKey": return "JP";
                case "NoChange": return shortName ? "N/C" : "No Change";
                case "MouseR": return shortName ? "MR" : "Right Mouse";
                case "Change": return "Change";
                case "Escape": return "Esc";
                case "Backspace": return shortName ? "Back" : "Backspace";
                case "CapsLock": return shortName ? "Caps" : "Caps Lock";
                case "LeftShift": return shortName ? "LShift" : "Left Shift";
                case "RightShift": return shortName ? "RShift" : "Right Shift";
                case "LeftCtrl": return shortName ? "LCtrl" : "Left Ctrl";
                case "RightCtrl": return shortName ? "RCtrl" : "Right Ctrl";
                case "LeftAlt": return shortName ? "LAlt" : "Left Alt";
                case "RightAlt": return shortName ? "RAlt" : "Right Alt";
                case "LeftWindows": return "Win";
                case "RightWindows": return "Win";
                case "Application": return "Menu";
                case "PrintScreen": return shortName ? "PrtSc" : "Print Screen";
                case "ScrollLock": return shortName ? "ScrLk" : "Scroll Lock";
                case "Pause": return shortName ? "Pse" : "Pause";
                case "Insert": return "Ins";
                case "PageDown": return shortName ? "PgDn" : "Page Down";
                case "ArrowUp": return "↑";
                case "ArrowDown": return "↓";
                case "ArrowLeft": return "←";
                case "ArrowRight": return "→";
                case "Tilde": return "~";
                case "Minus": return "-";
                case "Equal": return "=";
                case "LeftBracket": return "[";
                case "RightBracket": return "]";
                case "Backslash": return "\\";
                case "Semicolon": return ";";
                case "Quote": return "'";
                case "Comma": return ",";
                case "Period": return ".";
                case "Slash": return "/";
                case "NumLock": return shortName ? "NumLk" : "Num Lock";
                case "NumpadAdd": return "+";
                case "NumpadSubtract": return "-";
                case "NumpadMultiply": return "*";
                case "NumpadDivide": return "/";
                case "NumpadDecimal": return ".";
                case "NumpadEnter": return shortName ? "NumEnt" : "Numpad Enter";
                case "MediaPlayPause": return "Play";
                case "MediaStop": return "Stop";
                case "MediaPreviousTrack": return "Prev";
                case "MediaNextTrack": return "Next";
                case "VolumeMute": return "Mute";
                case "VolumeUp": return "Vol+";
                case "VolumeDown": return "Vol-";
                case "LaunchMail": return "Mail";
                case "LaunchApplication1": return "App1";
                case "LaunchApplication2": return "App2";
                case "BrowserHome": return "Home";
                case "BrowserSearch": return "Search";
                case "Calculator": return "Calc";
                case "OmenKey": return "OMEN";
                default:
                    if (name.StartsWith("Numpad", StringComparison.Ordinal) && name.Length > 6)
                        return "Num" + name.Substring(6);
                    return name;
            }
        }

        private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
        {
            float diameter = Math.Max(1F, radius * 2F);
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static RectangleF Inflate(RectangleF bounds, float amount)
        {
            return RectangleF.Inflate(bounds, amount, amount);
        }

        private static Color GetContrastColor(Color color)
        {
            double luminance = (color.R * 0.299) + (color.G * 0.587) + (color.B * 0.114);
            return luminance > 165 ? Color.FromArgb(24, 28, 38) : Color.White;
        }

        private static Dictionary<string, RgbColor> CloneColors(IDictionary<string, RgbColor> source)
        {
            return source == null
                ? new Dictionary<string, RgbColor>(StringComparer.Ordinal)
                : new Dictionary<string, RgbColor>(source, StringComparer.Ordinal);
        }
    }

    internal static class LightingUiColorExtensions
    {
        public static Color ToGdi(this RgbColor color)
        {
            return color == null ? Color.Black : Color.FromArgb(color.R, color.G, color.B);
        }
    }
}
