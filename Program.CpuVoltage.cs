using System;
using System.Threading.Tasks;
using System.Windows.Forms;
using OmenSuperHub.CpuVoltage;

namespace OmenSuperHub {
  static partial class Program {
    internal static string cpuVoltageCore = "null";
    internal static string cpuVoltageCache = "null";
    internal static int cpuVoltageWarned;
    internal static int cpuVoltageResetGuideShown;
    static ToolStripMenuItem cpuVoltageMenu;
    static ToolStripMenuItem cpuVoltageStatusItem;
    static ToolStripMenuItem cpuVoltageBackendItem;
    static ToolStripMenuItem cpuVoltageCoreCurrentItem;
    static ToolStripMenuItem cpuVoltageCacheCurrentItem;
    static ToolStripMenuItem cpuVoltageCoreMenu;
    static ToolStripMenuItem cpuVoltageCacheMenu;
    static ToolStripMenuItem cpuVoltageRefreshItem;
    static ToolStripTrackBar cpuVoltageCoreTrackBar;
    static ToolStripTrackBar cpuVoltageCacheTrackBar;
    static ToolStripMenuItem cpuVoltageCoreValueLabel;
    static ToolStripMenuItem cpuVoltageCacheValueLabel;
    static bool cpuVoltageUiUpdating;
    static bool cpuVoltageProbeStarted;
    static bool cpuVoltageProbingUi;
    static bool cpuVoltageRefreshingUi;
    static bool cpuVoltageBusyUi;
    static int cpuVoltageCoreHardware;
    static int cpuVoltageCacheHardware;

    static void BuildCpuVoltageMenu() {
      cpuVoltageMenu = new ToolStripMenuItem(Strings.CpuVoltageMenu);
      cpuVoltageMenu.DropDownOpening += (s, e) => {
        if (!cpuVoltageProbeStarted)
          StartCpuVoltageProbe();
        else if (!cpuVoltageProbingUi && !cpuVoltageBusyUi && !cpuVoltageRefreshingUi)
          StartCpuVoltageRefresh();
      };
      // 菜单展开期间 Refresh 会跳过 Enabled/Visible 变更，关闭后再同步一次。
      cpuVoltageMenu.DropDownClosed += (s, e) => RefreshCpuVoltageUi();

      cpuVoltageStatusItem = new ToolStripMenuItem(Strings.CpuVoltageDetecting) { Enabled = false };
      cpuVoltageBackendItem = new ToolStripMenuItem("") { Enabled = false };
      cpuVoltageCoreCurrentItem = new ToolStripMenuItem("") { Enabled = false };
      cpuVoltageCacheCurrentItem = new ToolStripMenuItem("") { Enabled = false };
      cpuVoltageMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.CpuVoltageMenuTip) { Enabled = false });
      cpuVoltageMenu.DropDownItems.Add(new ToolStripSeparator());
      cpuVoltageMenu.DropDownItems.Add(cpuVoltageStatusItem);
      cpuVoltageMenu.DropDownItems.Add(cpuVoltageBackendItem);
      cpuVoltageMenu.DropDownItems.Add(new ToolStripSeparator());

      cpuVoltageCoreMenu = new ToolStripMenuItem(Strings.CpuVoltageCoreMenu);
      cpuVoltageCoreMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.CpuVoltageTip) { Enabled = false });
      cpuVoltageCoreMenu.DropDownItems.Add(new ToolStripSeparator());
      cpuVoltageCoreMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "cpuVoltageCoreGroup", (s, e) => {
        cpuVoltageCore = "null";
        SaveConfig("CpuVoltageCoreOffset");
        UpdateCheckedState("cpuVoltageCoreGroup", Strings.NotSet);
      }, true));
      cpuVoltageCoreMenu.DropDownItems.Add(CreateMenuItem(Strings.CpuVoltageRestoreDefault, "cpuVoltageCoreGroup", (s, e) => {
        ApplyCpuVoltageValue(false, 0);
      }, false));
      cpuVoltageCoreMenu.DropDownItems.Add(CreateMenuItem(Strings.SetCpuVoltageSlider, "cpuVoltageCoreGroup", (s, e) => { }, false));

      cpuVoltageCoreTrackBar = new ToolStripTrackBar();
      cpuVoltageCoreTrackBar.Minimum = -100;
      cpuVoltageCoreTrackBar.Maximum = 0;
      cpuVoltageCoreTrackBar.Value = 0;
      cpuVoltageCoreTrackBar.TickFrequency = 10;
      cpuVoltageCoreTrackBar.Width = 800;
      cpuVoltageCoreValueLabel = new ToolStripMenuItem("") { Enabled = false };
      cpuVoltageCoreTrackBar.ValueChanged += (s, e) => {
        if (cpuVoltageUiUpdating) return;
        cpuVoltageCoreValueLabel.Text = CpuVoltageService.FormatOffset(cpuVoltageCoreTrackBar.Value);
        UpdateCheckedState("cpuVoltageCoreGroup", Strings.SetCpuVoltageSlider);
      };
      cpuVoltageCoreTrackBar.MouseUp += (s, e) => ApplyCpuVoltageValue(false, cpuVoltageCoreTrackBar.Value);
      cpuVoltageCoreMenu.DropDownItems.Add(cpuVoltageCoreTrackBar);
      cpuVoltageCoreMenu.DropDownItems.Add(cpuVoltageCoreValueLabel);
      cpuVoltageMenu.DropDownItems.Add(cpuVoltageCoreMenu);

      cpuVoltageCacheMenu = new ToolStripMenuItem(Strings.CpuVoltageCacheMenu);
      cpuVoltageCacheMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.CpuVoltageCacheTip) { Enabled = false });
      cpuVoltageCacheMenu.DropDownItems.Add(new ToolStripSeparator());
      cpuVoltageCacheMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "cpuVoltageCacheGroup", (s, e) => {
        cpuVoltageCache = "null";
        SaveConfig("CpuVoltageCacheOffset");
        UpdateCheckedState("cpuVoltageCacheGroup", Strings.NotSet);
      }, true));
      cpuVoltageCacheMenu.DropDownItems.Add(CreateMenuItem(Strings.CpuVoltageRestoreDefault, "cpuVoltageCacheGroup", (s, e) => {
        ApplyCpuVoltageValue(true, 0);
      }, false));
      cpuVoltageCacheMenu.DropDownItems.Add(CreateMenuItem(Strings.SetCpuVoltageSlider, "cpuVoltageCacheGroup", (s, e) => { }, false));

      cpuVoltageCacheTrackBar = new ToolStripTrackBar();
      cpuVoltageCacheTrackBar.Minimum = -100;
      cpuVoltageCacheTrackBar.Maximum = 0;
      cpuVoltageCacheTrackBar.Value = 0;
      cpuVoltageCacheTrackBar.TickFrequency = 10;
      cpuVoltageCacheTrackBar.Width = 800;
      cpuVoltageCacheValueLabel = new ToolStripMenuItem("") { Enabled = false };
      cpuVoltageCacheTrackBar.ValueChanged += (s, e) => {
        if (cpuVoltageUiUpdating) return;
        cpuVoltageCacheValueLabel.Text = CpuVoltageService.FormatOffset(cpuVoltageCacheTrackBar.Value);
        UpdateCheckedState("cpuVoltageCacheGroup", Strings.SetCpuVoltageSlider);
      };
      cpuVoltageCacheTrackBar.MouseUp += (s, e) => ApplyCpuVoltageValue(true, cpuVoltageCacheTrackBar.Value);
      cpuVoltageCacheMenu.DropDownItems.Add(cpuVoltageCacheTrackBar);
      cpuVoltageCacheMenu.DropDownItems.Add(cpuVoltageCacheValueLabel);
      cpuVoltageMenu.DropDownItems.Add(cpuVoltageCacheMenu);

      cpuVoltageMenu.DropDownItems.Add(new ToolStripSeparator());
      cpuVoltageMenu.DropDownItems.Add(cpuVoltageCoreCurrentItem);
      cpuVoltageMenu.DropDownItems.Add(cpuVoltageCacheCurrentItem);
      cpuVoltageMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.CpuVoltageResetGuideTitle,
        null, (s, e) => ShowCpuVoltageResetGuide()));
      cpuVoltageMenu.DropDownItems.Add(new ToolStripSeparator());

      cpuVoltageRefreshItem = new ToolStripMenuItem(Strings.CpuVoltageRefresh,
        null, (s, e) => StartCpuVoltageProbe());
      cpuVoltageMenu.DropDownItems.Add(cpuVoltageRefreshItem);

      performanceControlMenu.DropDownItems.Add(cpuVoltageMenu);
      RefreshCpuVoltageUi();
    }

    static void StartCpuVoltageProbe() {
      if (cpuVoltageProbingUi || cpuVoltageBusyUi) return;
      cpuVoltageProbingUi = true;
      cpuVoltageBusyUi = true;
      cpuVoltageProbeStarted = true;
      SetCpuVoltageDetectingUi();
      Task.Run(() => {
        string error = null;
        bool ok = false;
        try {
          ok = CpuVoltageService.Probe(true, out error);
        } catch (Exception ex) {
          error = ex.Message;
        }
        uiContext.Post(_ => {
          cpuVoltageProbingUi = false;
          cpuVoltageBusyUi = false;
          RefreshCpuVoltageUi();
          if (!ok)
            Logger.Error("CPU 降电压：探测失败：" + (error ?? "没有可用的降电压后端"));
        }, null);
      });
    }

    static void StartCpuVoltageRefresh() {
      if (cpuVoltageRefreshingUi || cpuVoltageProbingUi || cpuVoltageBusyUi) return;
      cpuVoltageRefreshingUi = true;
      Task.Run(() => {
        string error = null;
        bool ok = false;
        try {
          ok = CpuVoltageService.RefreshReading(out error);
        } catch (Exception ex) {
          error = ex.Message;
        }
        uiContext.Post(_ => {
          cpuVoltageRefreshingUi = false;
          RefreshCpuVoltageUi();
          if (!ok)
            Logger.Error("CPU 降电压：刷新当前值失败：" + (error ?? "未知错误"));
        }, null);
      });
    }

    static void SetCpuVoltageDetectingUi() {
      if (cpuVoltageStatusItem != null)
        cpuVoltageStatusItem.Text = Strings.CpuVoltageDetecting;
      if (cpuVoltageBackendItem != null)
        cpuVoltageBackendItem.Text = Strings.CpuVoltageBackendNone;
      if (cpuVoltageStatusItem != null)
        cpuVoltageStatusItem.ToolTipText = "";
    }

    static void RefreshCpuVoltageUi() {
      if (cpuVoltageMenu == null) return;

      // 关键：绝不在这里读取 CpuVoltageService 的加锁属性。
      // Probe() 可能正在连接 XTU3SERVICE，旧代码会让 UI 线程卡在 lock 上，
      // 菜单表现为“卡死，过一会自动消失”。TryGetSnapshot 只做零等待尝试。
      CpuVoltageBackendKind backend;
      CpuVoltageReading reading;
      string lastError;
      string xtuError;
      if (!CpuVoltageService.TryGetSnapshot(out backend, out reading, out lastError, out xtuError)) {
        SetCpuVoltageDetectingUi();
        return;
      }

      bool busy = cpuVoltageBusyUi;
      bool menuOpen = cpuVoltageMenu.DropDown.Visible;

      if (busy) {
        cpuVoltageStatusItem.Text = Strings.CpuVoltageDetecting;
        cpuVoltageBackendItem.Text = Strings.CpuVoltageBackendNone;
      } else if (backend == CpuVoltageBackendKind.Xtu) {
        cpuVoltageStatusItem.Text = Strings.CpuVoltageStatusXtuDirect;
        cpuVoltageBackendItem.Text = Strings.CpuVoltageBackendXtuDirect;
      } else if (backend == CpuVoltageBackendKind.Bios) {
        cpuVoltageStatusItem.Text = string.IsNullOrEmpty(xtuError)
          ? Strings.CpuVoltageStatusBios
          : Strings.CpuVoltageStatusBiosFallback;
        cpuVoltageBackendItem.Text = Strings.CpuVoltageBackendBios;
      } else {
        cpuVoltageStatusItem.Text = Strings.CpuVoltageStatusUnavailable;
        cpuVoltageBackendItem.Text = Strings.CpuVoltageBackendNone;
      }

      bool hasCore = !busy && reading != null && reading.CoreEnabled &&
                     (backend == CpuVoltageBackendKind.Xtu || backend == CpuVoltageBackendKind.Bios);
      bool hasCache = !busy && reading != null && reading.SupportsCache && reading.CacheEnabled &&
                      backend == CpuVoltageBackendKind.Xtu;
      cpuVoltageCacheMenu.ToolTipText = hasCache ? null : Strings.CpuVoltageCacheRequiresXtu;

      // 菜单展开时不要修改 Visible/Enabled：WinForms 会在下拉菜单可见时
      // 关闭被禁用/隐藏的子菜单，造成“菜单突然销毁”。等 DropDownClosed 再同步。
      if (!menuOpen) {
        if (cpuVoltageRefreshItem != null) cpuVoltageRefreshItem.Enabled = !busy;
        cpuVoltageCoreMenu.Enabled = hasCore;
        cpuVoltageCacheMenu.Enabled = hasCache;
      } else {
        if (!cpuVoltageCoreMenu.DropDown.Visible && hasCore)
          cpuVoltageCoreMenu.Enabled = true;
        if (!cpuVoltageCacheMenu.DropDown.Visible && hasCache)
          cpuVoltageCacheMenu.Enabled = true;
      }

      cpuVoltageUiUpdating = true;
      try {
        if (hasCore) {
          int coreSliderValue = reading.ValuesKnown
            ? reading.Core
            : (CpuVoltageService.ParseOffset(cpuVoltageCore) ?? 0);
          cpuVoltageCoreHardware = reading.Core;
          cpuVoltageCoreTrackBar.Value = ClampVoltage(coreSliderValue);
          cpuVoltageCoreValueLabel.Text = CpuVoltageService.FormatOffset(cpuVoltageCoreTrackBar.Value);
          cpuVoltageCoreCurrentItem.Text = Strings.CpuVoltageCurrentCore + " " +
            (reading.ValuesKnown ? reading.Core + " mV" : Strings.CpuVoltageCurrentUnknown);
          UpdateCheckedState("cpuVoltageCoreGroup",
            CpuVoltageService.ParseOffset(cpuVoltageCore) == null ? Strings.NotSet : Strings.SetCpuVoltageSlider);
        } else {
          cpuVoltageCoreCurrentItem.Text = Strings.CpuVoltageCurrentCore + " --";
        }

        if (hasCache) {
          int cacheSliderValue = reading.ValuesKnown
            ? reading.Cache.Value
            : (CpuVoltageService.ParseOffset(cpuVoltageCache) ?? 0);
          cpuVoltageCacheHardware = reading.Cache.Value;
          cpuVoltageCacheTrackBar.Value = ClampVoltage(cacheSliderValue);
          cpuVoltageCacheValueLabel.Text = CpuVoltageService.FormatOffset(cpuVoltageCacheTrackBar.Value);
          cpuVoltageCacheCurrentItem.Text = Strings.CpuVoltageCurrentCache + " " +
            (reading.ValuesKnown ? reading.Cache.Value + " mV" : Strings.CpuVoltageCurrentUnknown);
          UpdateCheckedState("cpuVoltageCacheGroup",
            CpuVoltageService.ParseOffset(cpuVoltageCache) == null ? Strings.NotSet : Strings.SetCpuVoltageSlider);
        } else {
          cpuVoltageCacheCurrentItem.Text = Strings.CpuVoltageCurrentCache + " --";
        }
      } finally {
        cpuVoltageUiUpdating = false;
      }

      if (reading != null && !string.IsNullOrEmpty(reading.Error))
        cpuVoltageStatusItem.ToolTipText = reading.Error;
      else if (backend == CpuVoltageBackendKind.None && !string.IsNullOrEmpty(lastError))
        cpuVoltageStatusItem.ToolTipText = lastError;
      else if (backend != CpuVoltageBackendKind.Xtu && !string.IsNullOrEmpty(xtuError))
        cpuVoltageStatusItem.ToolTipText = xtuError;
      else
        cpuVoltageStatusItem.ToolTipText = "";
    }

    static int ClampVoltage(int value) {
      if (value < -100) return -100;
      if (value > 0) return 0;
      return value;
    }

    static bool ConfirmCpuVoltageRisk() {
      if (cpuVoltageWarned == 1) return true;
      DialogResult result = MessageBox.Show(
        Strings.CpuVoltageWarningText,
        Strings.CpuVoltageWarningTitle,
        MessageBoxButtons.YesNo,
        MessageBoxIcon.Warning,
        MessageBoxDefaultButton.Button2);
      if (result != DialogResult.Yes) return false;
      cpuVoltageWarned = 1;
      SaveConfig("CpuVoltageWarned");
      return true;
    }

    static bool ShowCpuVoltageResetGuide() {
      using (var form = new CpuVoltageResetGuideForm()) {
        return form.ShowDialog() == DialogResult.OK;
      }
    }

    static bool ConfirmCpuVoltageResetGuide() {
      if (cpuVoltageResetGuideShown == 1) return true;
      if (!ShowCpuVoltageResetGuide()) return false;
      cpuVoltageResetGuideShown = 1;
      SaveConfig("CpuVoltageResetGuideShown");
      return true;
    }

    static void ApplyCpuVoltageValue(bool cache, int value) {
      if (cpuVoltageUiUpdating || cpuVoltageBusyUi) return;
      if (!ConfirmCpuVoltageRisk()) {
        RefreshCpuVoltageUi();
        return;
      }
      if (!ConfirmCpuVoltageResetGuide()) {
        RefreshCpuVoltageUi();
        return;
      }

      int? oldCore = CpuVoltageService.ParseOffset(cpuVoltageCore);
      int? oldCache = CpuVoltageService.ParseOffset(cpuVoltageCache);
      var target = new CpuVoltageTarget();
      if (cache) target.Cache = value;
      else target.Core = value;

      cpuVoltageBusyUi = true;
      RefreshCpuVoltageUi();
      Task.Run(() => CpuVoltageService.Apply(target)).ContinueWith(task => {
        CpuVoltageApplyResult result;
        try {
          result = task.Result;
        } catch (Exception ex) {
          result = new CpuVoltageApplyResult {
            Error = (ex.InnerException != null ? ex.InnerException.Message : ex.Message)
          };
        }
        uiContext.Post(_ => {
          cpuVoltageBusyUi = false;
          if (!result.Success) {
            cpuVoltageCore = CpuVoltageService.FormatOffset(oldCore);
            cpuVoltageCache = CpuVoltageService.FormatOffset(oldCache);
            MessageBox.Show(result.Error ?? Strings.CpuVoltageApplyFailed,
              Strings.CpuVoltageMenu, MessageBoxButtons.OK, MessageBoxIcon.Error);
            RefreshCpuVoltageUi();
            return;
          }
          if (cache) cpuVoltageCache = value + " mV";
          else cpuVoltageCore = value + " mV";
          SaveConfig(cache ? "CpuVoltageCacheOffset" : "CpuVoltageCoreOffset");

          string successMessage = result.Warning;
          string successTitle = Strings.CpuVoltageMenu;
          if (result.RequiresReboot) {
            successTitle = Strings.CpuVoltageBiosRebootTitle;
            successMessage = string.IsNullOrEmpty(successMessage)
              ? Strings.CpuVoltageBiosRebootText
              : successMessage + "\r\n\r\n" + Strings.CpuVoltageBiosRebootText;
          }
          if (!string.IsNullOrEmpty(successMessage))
            MessageBox.Show(successMessage, successTitle,
              MessageBoxButtons.OK, MessageBoxIcon.Information);
          RefreshCpuVoltageUi();
        }, null);
      });
    }
  }
}
