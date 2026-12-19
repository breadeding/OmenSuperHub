using System;
using System.Drawing;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace OmenSuperHub {
  internal interface IAppThemeAware {
    void ApplyAppTheme();
  }

  internal sealed class AppThemePalette {
    internal AppThemePalette(bool dark) {
      IsDark = dark;
      Window = dark ? Color.FromArgb(32, 32, 32) : Color.FromArgb(245, 247, 250);
      Surface = dark ? Color.FromArgb(45, 45, 45) : Color.White;
      Input = dark ? Color.FromArgb(38, 38, 38) : Color.White;
      Menu = dark ? Color.FromArgb(43, 43, 43) : Color.FromArgb(253, 253, 253);
      Button = dark ? Color.FromArgb(55, 55, 55) : Color.White;
      Text = dark ? Color.FromArgb(241, 241, 241) : Color.FromArgb(30, 30, 30);
      SecondaryText = dark ? Color.FromArgb(184, 184, 184) : Color.FromArgb(85, 85, 85);
      DisabledText = dark ? Color.FromArgb(137, 137, 137) : Color.FromArgb(109, 109, 109);
      Border = dark ? Color.FromArgb(72, 72, 72) : Color.FromArgb(220, 225, 230);
      Grid = dark ? Color.FromArgb(62, 62, 62) : Color.FromArgb(232, 236, 240);
      Highlight = dark ? Color.FromArgb(62, 62, 66) : Color.FromArgb(232, 242, 252);
      Accent = dark ? Color.FromArgb(96, 165, 250) : Color.FromArgb(0, 122, 204);
    }

    internal bool IsDark { get; private set; }
    internal Color Window { get; private set; }
    internal Color Surface { get; private set; }
    internal Color Input { get; private set; }
    internal Color Menu { get; private set; }
    internal Color Button { get; private set; }
    internal Color Text { get; private set; }
    internal Color SecondaryText { get; private set; }
    internal Color DisabledText { get; private set; }
    internal Color Border { get; private set; }
    internal Color Grid { get; private set; }
    internal Color Highlight { get; private set; }
    internal Color Accent { get; private set; }
  }

  internal static class AppTheme {
    internal const string LightMode = "light";
    internal const string DarkMode = "dark";
    internal const string SystemMode = "system";
    internal const string PreserveColorsTag = "app-theme-preserve-colors";

    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private static readonly ConditionalWeakTable<Form, object> NativeThemeHooks =
      new ConditionalWeakTable<Form, object>();
    private static ContextMenuStrip trayMenu;
    private static bool systemEventsAttached;
    private static bool applying;

    internal static string CurrentMode { get; private set; } = SystemMode;
    internal static AppThemePalette Palette { get; private set; } = new AppThemePalette(false);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string subApplicationName, string subIdList);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter,
      int x, int y, int cx, int cy, uint flags);

    internal static string NormalizeMode(string mode) {
      if (string.Equals(mode, LightMode, StringComparison.OrdinalIgnoreCase)) return LightMode;
      if (string.Equals(mode, DarkMode, StringComparison.OrdinalIgnoreCase)) return DarkMode;
      return SystemMode;
    }

    internal static void Initialize(string mode, ContextMenuStrip menu) {
      trayMenu = menu;
      CurrentMode = NormalizeMode(mode);
      Palette = new AppThemePalette(ResolveDarkMode(CurrentMode));
      if (!systemEventsAttached) {
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        systemEventsAttached = true;
      }
      Apply();
    }

    internal static void SetMode(string mode) {
      CurrentMode = NormalizeMode(mode);
      Palette = new AppThemePalette(ResolveDarkMode(CurrentMode));
      Apply();
    }

    internal static bool IsSystemDarkMode() {
      try {
        object value = Registry.GetValue(
          @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
          "AppsUseLightTheme", 1);
        return value == null || Convert.ToInt32(value) == 0;
      } catch {
        return false;
      }
    }

    private static bool ResolveDarkMode(string mode) {
      if (mode == DarkMode) return true;
      if (mode == LightMode) return false;
      return IsSystemDarkMode();
    }

    private static void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) {
      if (e.Category != UserPreferenceCategory.General || CurrentMode != SystemMode) return;
      bool dark = IsSystemDarkMode();
      if (Palette.IsDark == dark) return;

      Action apply = () => {
        if (CurrentMode != SystemMode) return;
        Palette = new AppThemePalette(IsSystemDarkMode());
        Apply();
      };
      if (trayMenu != null && !trayMenu.IsDisposed && trayMenu.IsHandleCreated && trayMenu.InvokeRequired) {
        try {
          trayMenu.BeginInvoke(apply);
          return;
        } catch (InvalidOperationException) { }
      }
      apply();
    }

    internal static void Apply() {
      if (applying) return;
      applying = true;
      try {
        if (trayMenu != null && !trayMenu.IsDisposed) Apply(trayMenu);
        foreach (Form form in Application.OpenForms.Cast<Form>().ToArray()) {
          if (!form.IsDisposed) Apply(form);
        }
      } finally {
        applying = false;
      }
    }

    internal static void Apply(ContextMenuStrip menu) {
      if (menu == null || menu.IsDisposed) return;
      var renderer = new AppToolStripRenderer(Palette);
      ApplyToolStrip(menu, renderer);
      ApplyToolStripItems(menu.Items, renderer);
      menu.Invalidate();
    }

    internal static void Apply(Form form) {
      if (form == null || form.IsDisposed || form is FloatingForm) return;

      object ignored;
      if (!NativeThemeHooks.TryGetValue(form, out ignored)) {
        NativeThemeHooks.Add(form, new object());
        form.HandleCreated += (sender, args) => ApplyNativeTheme(form);
        form.Shown += (sender, args) => ApplyNativeTheme(form);
      }

      ApplyControlTree(form);
      var themeAware = form as IAppThemeAware;
      themeAware?.ApplyAppTheme();
      ApplyNativeTheme(form);
      form.Invalidate(true);
    }

    private static void ApplyControlTree(Control control) {
      if (control == null || control.IsDisposed) return;
      if (string.Equals(control.Tag as string, PreserveColorsTag, StringComparison.Ordinal)) return;

      AppThemePalette palette = Palette;
      control.ForeColor = control.Enabled ? palette.Text : palette.DisabledText;

      var toolStrip = control as ToolStrip;
      if (toolStrip != null) {
        var renderer = new AppToolStripRenderer(palette);
        ApplyToolStrip(toolStrip, renderer);
        ApplyToolStripItems(toolStrip.Items, renderer);
      } else {
        var button = control as Button;
        var textBox = control as TextBoxBase;
        if (button != null) {
          button.BackColor = palette.Button;
          button.FlatStyle = FlatStyle.Flat;
          button.FlatAppearance.BorderColor = palette.Border;
          button.FlatAppearance.MouseOverBackColor = palette.Highlight;
          button.FlatAppearance.MouseDownBackColor = palette.Highlight;
        } else if (textBox != null) {
          textBox.BackColor = textBox.ReadOnly && textBox.BorderStyle == BorderStyle.None
            ? GetParentBackground(control)
            : palette.Input;
        } else if (control is ListBox || control is ListView || control is ComboBox || control is NumericUpDown) {
          control.BackColor = palette.Input;
        } else if (control is Label || control is CheckBox || control is RadioButton ||
                   control is GroupBox || control is LinkLabel) {
          control.BackColor = GetParentBackground(control);
          if (!control.Enabled) control.ForeColor = palette.DisabledText;
          var link = control as LinkLabel;
          if (link != null) {
            link.LinkColor = palette.Accent;
            link.ActiveLinkColor = palette.Accent;
            link.VisitedLinkColor = palette.Accent;
          }
        } else {
          control.BackColor = control is Form || control is Panel || control is TableLayoutPanel ||
            control is FlowLayoutPanel || control is SplitContainer || control is TabControl
            ? palette.Window
            : palette.Surface;
        }
      }

      ApplyNativeControlTheme(control);
      foreach (Control child in control.Controls) ApplyControlTree(child);
    }

    private static Color GetParentBackground(Control control) {
      return control.Parent != null ? control.Parent.BackColor : Palette.Window;
    }

    private static void ApplyToolStrip(ToolStrip strip, ToolStripRenderer renderer) {
      strip.Renderer = renderer;
      strip.BackColor = strip is StatusStrip ? Palette.Surface : Palette.Menu;
      strip.ForeColor = Palette.Text;
      strip.GripStyle = ToolStripGripStyle.Hidden;
    }

    private static void ApplyToolStripItems(ToolStripItemCollection items, ToolStripRenderer renderer) {
      foreach (ToolStripItem item in items) {
        item.BackColor = Palette.Menu;
        item.ForeColor = item.Enabled ? Palette.Text : Palette.DisabledText;

        var host = item as ToolStripControlHost;
        if (host != null) {
          host.Control.BackColor = item is ToolStripTextBox ? Palette.Input : Palette.Menu;
          host.Control.ForeColor = Palette.Text;
          ApplyNativeControlTheme(host.Control);
        }

        var menuItem = item as ToolStripMenuItem;
        if (menuItem != null && menuItem.HasDropDownItems) {
          menuItem.DropDown.Renderer = renderer;
          menuItem.DropDown.BackColor = Palette.Menu;
          menuItem.DropDown.ForeColor = Palette.Text;
          ApplyToolStripItems(menuItem.DropDownItems, renderer);
        }
      }
    }

    private static void ApplyNativeTheme(Form form) {
      if (form == null || form.IsDisposed) return;
      if (form.IsHandleCreated) {
        int useDarkMode = Palette.IsDark ? 1 : 0;
        int result = DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkMode,
          ref useDarkMode, Marshal.SizeOf(typeof(int)));
        if (result != 0) {
          DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkModeBefore20H1,
            ref useDarkMode, Marshal.SizeOf(typeof(int)));
        }
        if (form.Visible) {
          SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
      }
      ApplyNativeControlThemes(form);
    }

    private static void ApplyNativeControlThemes(Control parent) {
      foreach (Control control in parent.Controls) {
        ApplyNativeControlTheme(control);
        ApplyNativeControlThemes(control);
      }
    }

    private static void ApplyNativeControlTheme(Control control) {
      if (!control.IsHandleCreated || control.IsDisposed) return;
      if (!(control is TextBoxBase) && !(control is ListView) &&
          !(control is TreeView) && !(control is ComboBox)) return;
      try {
        SetWindowTheme(control.Handle, Palette.IsDark ? "DarkMode_Explorer" : "Explorer", null);
      } catch (EntryPointNotFoundException) { }
    }
  }

  internal sealed class AppToolStripRenderer : ToolStripProfessionalRenderer {
    private readonly AppThemePalette palette;

    internal AppToolStripRenderer(AppThemePalette palette)
      : base(new AppThemeColorTable(palette)) {
      this.palette = palette;
      RoundedEdges = false;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
      e.TextColor = e.Item.Enabled ? palette.Text : palette.DisabledText;
      base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) {
      e.ArrowColor = e.Item.Enabled ? palette.Text : palette.DisabledText;
      base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
      Rectangle bounds = e.ImageRectangle;
      using (Brush background = new SolidBrush(palette.Highlight))
        e.Graphics.FillRectangle(background, bounds);
      using (Pen border = new Pen(palette.Border))
        e.Graphics.DrawRectangle(border, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);

      var graphicsState = e.Graphics.Save();
      try {
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        Color checkColor = e.Item.Enabled ? palette.Text : palette.DisabledText;
        using (var pen = new Pen(checkColor, Math.Max(1.6f, bounds.Width / 8f))) {
          pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
          pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
          pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
          e.Graphics.DrawLines(pen, new[] {
            new PointF(bounds.Left + bounds.Width * 0.20f, bounds.Top + bounds.Height * 0.52f),
            new PointF(bounds.Left + bounds.Width * 0.42f, bounds.Top + bounds.Height * 0.72f),
            new PointF(bounds.Left + bounds.Width * 0.80f, bounds.Top + bounds.Height * 0.28f),
          });
        }
      } finally {
        e.Graphics.Restore(graphicsState);
      }
    }
  }

  internal sealed class AppThemeColorTable : ProfessionalColorTable {
    private readonly AppThemePalette palette;

    internal AppThemeColorTable(AppThemePalette palette) {
      this.palette = palette;
    }

    private static Color Lighten(Color color, int amount) {
      return Color.FromArgb(
        Math.Min(255, color.R + amount),
        Math.Min(255, color.G + amount),
        Math.Min(255, color.B + amount));
    }

    public override Color MenuStripGradientBegin => palette.Menu;
    public override Color MenuStripGradientEnd => palette.Menu;
    public override Color ToolStripDropDownBackground => palette.IsDark ? palette.Menu : base.ToolStripDropDownBackground;
    public override Color ToolStripGradientBegin => palette.Menu;
    public override Color ToolStripGradientMiddle => palette.Menu;
    public override Color ToolStripGradientEnd => palette.Menu;
    public override Color ToolStripContentPanelGradientBegin => palette.Menu;
    public override Color ToolStripContentPanelGradientEnd => palette.Menu;
    public override Color ToolStripPanelGradientBegin => palette.Menu;
    public override Color ToolStripPanelGradientEnd => palette.Menu;
    public override Color ToolStripBorder => palette.Border;
    public override Color MenuBorder => palette.Border;
    public override Color MenuItemBorder => palette.Accent;
    public override Color MenuItemSelected => palette.Highlight;
    public override Color MenuItemSelectedGradientBegin => palette.Highlight;
    public override Color MenuItemSelectedGradientEnd => palette.Highlight;
    public override Color MenuItemPressedGradientBegin => palette.Highlight;
    public override Color MenuItemPressedGradientMiddle => palette.Highlight;
    public override Color MenuItemPressedGradientEnd => palette.Highlight;
    public override Color ImageMarginGradientBegin => palette.IsDark ? Lighten(palette.Menu, 1) : base.ImageMarginGradientBegin;
    public override Color ImageMarginGradientMiddle => palette.IsDark ? Lighten(palette.Menu, 5) : base.ImageMarginGradientMiddle;
    public override Color ImageMarginGradientEnd => palette.IsDark ? Lighten(palette.Menu, 13) : base.ImageMarginGradientEnd;
    public override Color ImageMarginRevealedGradientBegin => palette.Surface;
    public override Color ImageMarginRevealedGradientMiddle => palette.Surface;
    public override Color ImageMarginRevealedGradientEnd => palette.Surface;
    public override Color SeparatorDark => palette.Border;
    public override Color SeparatorLight => palette.Menu;
    public override Color StatusStripGradientBegin => palette.Surface;
    public override Color StatusStripGradientEnd => palette.Surface;
    public override Color CheckBackground => palette.Highlight;
    public override Color CheckSelectedBackground => palette.Highlight;
    public override Color CheckPressedBackground => palette.Highlight;
    public override Color ButtonSelectedHighlight => palette.Highlight;
    public override Color ButtonSelectedHighlightBorder => palette.Accent;
    public override Color ButtonPressedHighlight => palette.Highlight;
    public override Color ButtonPressedHighlightBorder => palette.Accent;
    public override Color ButtonCheckedHighlight => palette.Highlight;
    public override Color ButtonCheckedHighlightBorder => palette.Accent;
    public override Color ButtonSelectedBorder => palette.Accent;
    public override Color ButtonPressedBorder => palette.Accent;
    public override Color ButtonSelectedGradientBegin => palette.Highlight;
    public override Color ButtonSelectedGradientMiddle => palette.Highlight;
    public override Color ButtonSelectedGradientEnd => palette.Highlight;
    public override Color ButtonPressedGradientBegin => palette.Highlight;
    public override Color ButtonPressedGradientMiddle => palette.Highlight;
    public override Color ButtonPressedGradientEnd => palette.Highlight;
    public override Color ButtonCheckedGradientBegin => palette.Highlight;
    public override Color ButtonCheckedGradientMiddle => palette.Highlight;
    public override Color ButtonCheckedGradientEnd => palette.Highlight;
    public override Color OverflowButtonGradientBegin => palette.Menu;
    public override Color OverflowButtonGradientMiddle => palette.Menu;
    public override Color OverflowButtonGradientEnd => palette.Menu;
    public override Color GripDark => palette.Border;
    public override Color GripLight => palette.SecondaryText;
    public override Color RaftingContainerGradientBegin => palette.Menu;
    public override Color RaftingContainerGradientEnd => palette.Menu;
  }
}
