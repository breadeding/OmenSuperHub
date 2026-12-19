using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace OmenSuperHub {
  /// <summary>
  /// 首次实际写入降电压前展示的 BIOS 重置方法。
  /// 正文、标题和 URL 使用只读 TextBox，便于选中/复制；链接通过独立按钮打开。
  /// </summary>
  internal sealed class CpuVoltageResetGuideForm : Form {
    internal const string HpBiosResetUrl =
      "https://support.hp.com/cn-zh/document/ish_4120915-4029059-16";

    internal CpuVoltageResetGuideForm() {
      Text = Strings.CpuVoltageResetGuideTitle;
      StartPosition = FormStartPosition.CenterScreen;
      FormBorderStyle = FormBorderStyle.Sizable;
      MaximizeBox = true;
      MinimizeBox = false;
      ShowInTaskbar = false;
      ShowIcon = false;
      TopMost = true;
      AutoScaleDimensions = new SizeF(96F, 96F);
      AutoScaleMode = AutoScaleMode.Dpi;
      Font = SystemFonts.MessageBoxFont;
      ClientSize = new Size(820, 520);
      MinimumSize = new Size(760, 480);

      var root = new TableLayoutPanel {
        Dock = DockStyle.Fill,
        Padding = new Padding(20),
        ColumnCount = 1,
        RowCount = 4
      };
      root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
      root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
      root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
      root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

      var heading = new TextBox {
        Text = Strings.CpuVoltageResetGuideHeading,
        ReadOnly = true,
        Multiline = true,
        WordWrap = false,
        ScrollBars = ScrollBars.None,
        BorderStyle = BorderStyle.None,
        BackColor = SystemColors.Control,
        Font = new Font(Font, FontStyle.Bold),
        Dock = DockStyle.Fill,
        Height = 28,
        TabStop = false,
        ShortcutsEnabled = true,
        HideSelection = false,
        Margin = new Padding(0, 0, 0, 10)
      };

      var body = new TextBox {
        Text = NormalizeNewlines(Strings.CpuVoltageResetGuideText),
        ReadOnly = true,
        Multiline = true,
        WordWrap = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.FixedSingle,
        BackColor = SystemColors.Window,
        Dock = DockStyle.Fill,
        TabStop = true,
        ShortcutsEnabled = true,
        HideSelection = false,
        Margin = new Padding(0, 0, 0, 12)
      };

      var linkRow = new TableLayoutPanel {
        Dock = DockStyle.Fill,
        AutoSize = true,
        ColumnCount = 3,
        RowCount = 1,
        Margin = new Padding(0, 0, 0, 12)
      };
      linkRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
      linkRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
      linkRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

      var linkCaption = new Label {
        Text = Strings.CpuVoltageResetGuideLinkCaption,
        AutoSize = true,
        Margin = new Padding(0, 5, 6, 0)
      };
      var linkText = new TextBox {
        Text = HpBiosResetUrl,
        ReadOnly = true,
        Multiline = false,
        BorderStyle = BorderStyle.FixedSingle,
        BackColor = SystemColors.Window,
        Dock = DockStyle.Fill,
        TabStop = true,
        ShortcutsEnabled = true,
        HideSelection = false,
        Margin = new Padding(0, 2, 8, 2)
      };
      var openButton = new Button {
        Text = Strings.CpuVoltageResetGuideOpenLink,
        AutoSize = true,
        Anchor = AnchorStyles.Right,
        Margin = new Padding(0)
      };
      openButton.Click += (s, e) => {
        try {
          Process.Start(new ProcessStartInfo {
            FileName = HpBiosResetUrl,
            UseShellExecute = true
          });
        } catch (Exception ex) {
          MessageBox.Show(ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
      };
      linkRow.Controls.Add(linkCaption, 0, 0);
      linkRow.Controls.Add(linkText, 1, 0);
      linkRow.Controls.Add(openButton, 2, 0);

      var buttons = new FlowLayoutPanel {
        Dock = DockStyle.Fill,
        AutoSize = true,
        FlowDirection = FlowDirection.RightToLeft,
        Margin = new Padding(0)
      };
      var okButton = new Button {
        Text = Strings.CpuVoltageResetGuideContinue,
        AutoSize = true,
        DialogResult = DialogResult.OK,
        Margin = new Padding(8, 0, 0, 0)
      };
      var cancelButton = new Button {
        Text = Strings.CpuVoltageResetGuideCancel,
        AutoSize = true,
        DialogResult = DialogResult.Cancel,
        Margin = new Padding(8, 0, 0, 0)
      };
      buttons.Controls.Add(okButton);
      buttons.Controls.Add(cancelButton);

      root.Controls.Add(heading, 0, 0);
      root.Controls.Add(body, 0, 1);
      root.Controls.Add(linkRow, 0, 2);
      root.Controls.Add(buttons, 0, 3);
      Controls.Add(root);

      AcceptButton = okButton;
      CancelButton = cancelButton;
      ActiveControl = okButton;
      FormClosing += (s, e) => {
        if (DialogResult == DialogResult.None)
          DialogResult = DialogResult.Cancel;
      };
      AppTheme.Apply(this);
    }

    private static string NormalizeNewlines(string value) {
      if (string.IsNullOrEmpty(value)) return value;
      return value.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
    }
  }
}
