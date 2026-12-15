using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using OmenSuperHub.IccMax;

namespace OmenSuperHub {
  static partial class Program {
    static ToolStripMenuItem iccMaxMenu;
    static ToolStripMenuItem iccMaxStatusItem;
    static ToolStripMenuItem iccMaxCurrentItem;
    static ToolStripMenuItem iccMaxNotSetItem;
    static ToolStripMenuItem iccMaxUnlimitedItem;
    static ToolStripMenuItem iccMaxSliderItem;
    static ToolStripMenuItem iccMaxRefreshItem;
    static ToolStripTrackBar iccMaxTrackBar;
    static ToolStripMenuItem iccMaxValueLabel;
    static bool iccMaxProbingUi;
    static bool iccMaxApplyingUi;
    static bool iccMaxUiUpdating;

    static void BuildIccMaxMenu() {
      if (IccMaxService.IsIntelPlatform()) {
        BuildXtuIccMaxMenu();
        return;
      }
      if (!IccMaxService.SupportsWmiIccMax(platformSettings))
        return;

      // 非 Intel 平台：保留原有 BIOS WMI 实现。
      ToolStripMenuItem menu = new ToolStripMenuItem(Strings.IccMaxMenu);
      menu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "iccMaxGroup", (s, e) => {
        iccMax = "null";
        SaveConfig("IccMax");
      }, true));
      for (int ampere = 150; ampere <= 350; ampere += 20) {
        int currentAmpere = ampere;
        menu.DropDownItems.Add(CreateMenuItem(currentAmpere + " A", "iccMaxGroup", (s, e) => {
          iccMax = currentAmpere + " A";
          OmenHardware.SetIccMaxByWmi((decimal)currentAmpere);
          SaveConfig("IccMax");
        }, false));
      }
      performanceControlMenu.DropDownItems.Add(menu);
    }

    static void BuildXtuIccMaxMenu() {
      iccMaxMenu = new ToolStripMenuItem(Strings.IccMaxMenu);
      iccMaxMenu.DropDownOpening += (s, e) => {
        if (!IccMaxService.XtuProbed && !iccMaxProbingUi)
          StartIccMaxProbe();
        else
          RefreshIccMaxUi();
      };
      iccMaxMenu.DropDownClosed += (s, e) => RefreshIccMaxUi();

      iccMaxStatusItem = new ToolStripMenuItem(Strings.IccMaxXtuDetecting) { Enabled = false };
      iccMaxCurrentItem = new ToolStripMenuItem(Strings.IccMaxCurrent + " --") { Enabled = false };
      iccMaxMenu.DropDownItems.Add(iccMaxStatusItem);
      iccMaxMenu.DropDownItems.Add(iccMaxCurrentItem);
      iccMaxMenu.DropDownItems.Add(new ToolStripSeparator());

      iccMaxNotSetItem = CreateMenuItem(Strings.NotSet, "iccMaxGroup", (s, e) => {
        iccMax = "null";
        SaveConfig("IccMax");
      }, true);
      iccMaxMenu.DropDownItems.Add(iccMaxNotSetItem);

      iccMaxUnlimitedItem = new ToolStripMenuItem(Strings.Unlimited) { Tag = "iccMaxGroup" };
      iccMaxUnlimitedItem.Click += (s, e) => {
        IccMaxXtuInfo info = IccMaxService.XtuInfo;
        if (info == null || !info.SupportsUnlimited) return;
        StartIccMaxXtuApply(info.UnlimitedValue, IccMaxService.UnlimitedConfigValue, true, iccMaxUnlimitedItem, true, true);
      };
      iccMaxMenu.DropDownItems.Add(iccMaxUnlimitedItem);

      iccMaxSliderItem = new ToolStripMenuItem(Strings.SetIccMaxSlider) {
        Enabled = false,
        Tag = "iccMaxGroup"
      };
      iccMaxMenu.DropDownItems.Add(iccMaxSliderItem);

      iccMaxTrackBar = new ToolStripTrackBar();
      iccMaxTrackBar.Minimum = 0;
      iccMaxTrackBar.Maximum = 0;
      iccMaxTrackBar.Value = 0;
      iccMaxTrackBar.Enabled = false;
      iccMaxTrackBar.Width = 800;
      iccMaxTrackBar.TickFrequency = 1;
      iccMaxTrackBar.ValueChanged += (s, e) => {
        if (iccMaxUiUpdating) return;
        IccMaxXtuInfo info = IccMaxService.XtuInfo;
        decimal amps;
        if (!TryGetIccMaxSliderValue(info, out amps)) return;
        iccMaxValueLabel.Text = IccMaxService.FormatAmps(amps);
        UpdateCheckedState("iccMaxGroup", null, iccMaxSliderItem);
      };
      iccMaxTrackBar.MouseUp += (s, e) => {
        if (iccMaxUiUpdating || iccMaxApplyingUi || iccMaxProbingUi) return;
        IccMaxXtuInfo info = IccMaxService.XtuInfo;
        decimal amps;
        if (!TryGetIccMaxSliderValue(info, out amps)) return;
        StartIccMaxXtuApply(amps, IccMaxService.FormatAmps(amps), false, iccMaxSliderItem, true, true);
      };
      iccMaxMenu.DropDownItems.Add(iccMaxTrackBar);

      iccMaxValueLabel = new ToolStripMenuItem("") { Enabled = false };
      iccMaxMenu.DropDownItems.Add(iccMaxValueLabel);
      iccMaxMenu.DropDownItems.Add(new ToolStripSeparator());

      iccMaxRefreshItem = new ToolStripMenuItem(Strings.IccMaxRefresh, null, (s, e) => StartIccMaxProbe());
      iccMaxMenu.DropDownItems.Add(iccMaxRefreshItem);

      performanceControlMenu.DropDownItems.Add(iccMaxMenu);
      RefreshIccMaxUi();
    }

    static bool TryGetIccMaxSliderValue(IccMaxXtuInfo info, out decimal amps) {
      amps = 0m;
      if (info == null || info.SupportedValues == null || info.SupportedValues.Length == 0)
        return false;
      int index = iccMaxTrackBar.Value;
      if (index < 0) index = 0;
      if (index >= info.SupportedValues.Length) index = info.SupportedValues.Length - 1;
      amps = info.SupportedValues[index];
      return true;
    }

    static void StartIccMaxProbe() {
      if (!IccMaxService.IsIntelPlatform() || iccMaxProbingUi || iccMaxApplyingUi)
        return;
      iccMaxProbingUi = true;
      RefreshIccMaxUi();
      Task.Run(() => {
        string error = null;
        bool ok = false;
        try {
          ok = IccMaxService.ProbeXtu(out error);
        } catch (Exception ex) {
          error = ex.Message;
        }
        uiContext.Post(_ => {
          iccMaxProbingUi = false;
          RefreshIccMaxUi();
          IccMaxXtuInfo info = IccMaxService.XtuInfo;
          if (ok && info != null) {
            Logger.Info(string.Format("IccMax：XTU 支持 Core IccMax，范围 {0} ~ {1} A，步进 {2} A",
              IccMaxService.FormatNumber(info.MinFinite),
              IccMaxService.FormatNumber(info.MaxFinite),
              IccMaxService.FormatNumber(info.Step)));
          } else {
            Logger.Error("IccMax：XTU 不可用：" + (IccMaxService.XtuError ?? error ?? "未知错误"));
          }
        }, null);
      });
    }

    static void RefreshIccMaxUi() {
      if (iccMaxMenu == null) return;
      IccMaxXtuInfo info = IccMaxService.XtuInfo;
      bool supported = !iccMaxProbingUi && info != null &&
                       info.SupportedValues != null && info.SupportedValues.Length >= 2;
      bool busy = iccMaxProbingUi || iccMaxApplyingUi;

      if (iccMaxApplyingUi) {
        iccMaxStatusItem.Text = Strings.IccMaxApplyInProgress;
        iccMaxStatusItem.ToolTipText = "";
      } else if (iccMaxProbingUi || (!IccMaxService.XtuProbed && !supported)) {
        iccMaxStatusItem.Text = Strings.IccMaxXtuDetecting;
        iccMaxStatusItem.ToolTipText = "";
      } else if (supported) {
        iccMaxStatusItem.Text = string.Format(Strings.IccMaxXtuRange,
          IccMaxService.FormatNumber(info.MinFinite),
          IccMaxService.FormatNumber(info.MaxFinite),
          IccMaxService.FormatNumber(info.Step));
        iccMaxStatusItem.ToolTipText = "";
      } else {
        iccMaxStatusItem.Text = Strings.IccMaxXtuUnsupported;
        iccMaxStatusItem.ToolTipText = IccMaxService.XtuError ?? "";
      }

      if (supported) {
        iccMaxCurrentItem.Text = Strings.IccMaxCurrent + " " +
          (info.ActiveIsUnlimited ? Strings.Unlimited : IccMaxService.FormatAmps(info.ActiveRaw));
      } else {
        iccMaxCurrentItem.Text = Strings.IccMaxCurrent + " --";
      }

      iccMaxUnlimitedItem.Enabled = supported && info.SupportsUnlimited && !busy;
      iccMaxSliderItem.Enabled = supported && !busy;
      iccMaxTrackBar.Enabled = supported && !busy;
      iccMaxRefreshItem.Enabled = !busy;
      iccMaxNotSetItem.Enabled = !busy;

      if (!supported || iccMaxApplyingUi)
        return;

      iccMaxUiUpdating = true;
      try {
        int maxIndex = info.SupportedValues.Length - 1;
        int index = FindIccMaxInitialIndex(info);
        iccMaxTrackBar.Minimum = 0;
        iccMaxTrackBar.Maximum = maxIndex;
        iccMaxTrackBar.TickFrequency = Math.Max(1, maxIndex / 10);
        if (iccMaxTrackBar.Value != index)
          iccMaxTrackBar.Value = index;
        iccMaxValueLabel.Text = IccMaxService.FormatAmps(info.SupportedValues[index]);
        if (!busy) {
          if (iccMax == "null")
            UpdateCheckedState("iccMaxGroup", Strings.NotSet);
          else if (IccMaxService.IsUnlimitedConfig(iccMax))
            UpdateCheckedState("iccMaxGroup", null, iccMaxUnlimitedItem);
          else
            UpdateCheckedState("iccMaxGroup", null, iccMaxSliderItem);
        }
      } finally {
        iccMaxUiUpdating = false;
      }
    }

    static int FindIccMaxInitialIndex(IccMaxXtuInfo info) {
      decimal target;
      if (!IccMaxService.IsUnlimitedConfig(iccMax) &&
          IccMaxService.TryParseAmps(iccMax, out target)) {
        return FindNearestIndex(info.SupportedValues, target);
      }
      if (info.ActiveIsUnlimited)
        return info.SupportedValues.Length - 1;
      if (info.ActiveRaw >= info.MinFinite && info.ActiveRaw <= info.MaxFinite)
        return FindNearestIndex(info.SupportedValues, info.ActiveRaw);
      return 0;
    }

    static int FindNearestIndex(decimal[] values, decimal target) {
      int index = Array.BinarySearch(values, target);
      if (index >= 0) return index;
      index = ~index;
      if (index <= 0) return 0;
      if (index >= values.Length) return values.Length - 1;
      return (target - values[index - 1] <= values[index] - target) ? index - 1 : index;
    }

    static void StartIccMaxXtuApply(decimal amps, string configValue, bool unlimited,
                                    ToolStripMenuItem targetItem, bool persist, bool showErrorDialog) {
      if (iccMaxApplyingUi || iccMaxProbingUi)
        return;
      IccMaxXtuInfo info = IccMaxService.XtuInfo;
      if (info != null && !unlimited && Array.BinarySearch(info.SupportedValues, amps) < 0)
        return;

      iccMaxApplyingUi = true;
      RefreshIccMaxUi();
      Task.Run(() => {
        IccMaxXtuApplyResult result;
        try {
          result = IccMaxService.ApplyXtu(amps);
        } catch (Exception ex) {
          result = new IccMaxXtuApplyResult { Error = ex.Message };
        }
        uiContext.Post(_ => {
          iccMaxApplyingUi = false;
          if (result.Success) {
            if (persist) {
              iccMax = configValue;
              SaveConfig("IccMax");
            }
            if (targetItem != null)
              UpdateCheckedState("iccMaxGroup", null, targetItem);
            if (!string.IsNullOrEmpty(result.Warning))
              Logger.Error("IccMax：" + result.Warning);
            Logger.Info("IccMax：已应用 " + (unlimited ? Strings.Unlimited : IccMaxService.FormatAmps(amps)) +
              (result.RequiresReboot ? "；需要重启后生效" : ""));
          }
          RefreshIccMaxUi();
          if (!result.Success) {
            Logger.Error("IccMax：应用失败：" + (result.Error ?? "未知错误"));
            if (showErrorDialog) {
              MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(),
                Strings.IccMaxApplyFailed + "：" + (result.Error ?? "未知错误"),
                Strings.Error, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
          }
        }, null);
      });
    }

    static void ApplyIccMaxFromConfig() {
      if (string.IsNullOrEmpty(iccMax) || iccMax == "null") {
        UpdateCheckedState("iccMaxGroup", Strings.NotSet);
        return;
      }

      if (IccMaxService.IsIntelPlatform()) {
        if (IccMaxService.IsUnlimitedConfig(iccMax)) {
          IccMaxXtuInfo info = IccMaxService.XtuInfo;
          decimal unlimitedValue = info != null ? info.UnlimitedValue : 4294967294m;
          StartIccMaxXtuApply(unlimitedValue, IccMaxService.UnlimitedConfigValue, true,
            iccMaxUnlimitedItem, false, false);
          return;
        }
        decimal amps;
        if (!IccMaxService.TryParseAmps(iccMax, out amps))
          return;
        StartIccMaxXtuApply(amps, IccMaxService.FormatAmps(amps), false, iccMaxSliderItem, false, false);
        return;
      }

      if (!IccMaxService.SupportsWmiIccMax(platformSettings))
        return;
      decimal wmiAmps;
      if (!IccMaxService.TryParseAmps(iccMax, out wmiAmps))
        return;
      string wmiError;
      if (IccMaxService.ApplyWmi(platformSettings, wmiAmps, out wmiError))
        UpdateCheckedState("iccMaxGroup", IccMaxService.FormatAmps(wmiAmps));
      else
        Logger.Error("IccMax：" + wmiError);
    }
  }
}