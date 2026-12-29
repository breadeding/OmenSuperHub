using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Hp.Bridge.Client.SDKs.McuSDK2.Common.DataStructure;
using Hp.Bridge.Client.SDKs.PerformanceControl.DataStructure;
using HP.Omen.Core.Common.NVidiaApi;
using HP.Omen.Core.Model.Device.Enums;
using HP.Omen.Core.Model.Device.Models;
using Microsoft.Win32;
using static HP.Omen.Core.Model.Device.Models.GraphicsSwitcherHelper;
using static OmenSuperHub.GpuAppManager;
using static OmenSuperHub.OmenHardware;
using static OmenSuperHub.OmenLighting;
using OmenSuperHub.App.Lighting;

namespace OmenSuperHub {
  static partial class Program {
    static ToolStripMenuItem languageMenu;

    static void InitTrayIcon() {
      // 登录自启时可能早于资源管理器就绪，先等待通知区域可用，避免 NIM_ADD 静默失败。
      WaitForShellReady();
      if (Process.GetCurrentProcess().SessionId != 0) {
        // Explorer 启动/重启后广播 TaskbarCreated，需要重新添加托盘图标。
        taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        trayShellWindow = new TrayShellWindow();
      }

      trayIcon = new NotifyIcon() {
        Icon = Properties.Resources.smallfan,
        ContextMenuStrip = new ContextMenuStrip(),
        Visible = true
      };
      trayIcon.MouseClick += TrayIcon_MouseClick;
      StartTrayIconSelfCheck();

      try {
        // 读取图标配置
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\OmenSuperHub")) {
          if (key != null) {
            customIcon = (string)key.GetValue("CustomIcon", "original");
            // 检查是否错误配置为自定义图标
            if (customIcon == "custom" && !CheckCustomIcon()) {
              customIcon = "original";
              SaveConfig("CustomIcon");
              trayIcon.Icon = Properties.Resources.smallfan;
              UpdateCheckedState("CustomIcon", Strings.IconOriginal);
            }
          }
        }
      } catch (Exception ex) {
        Logger.Error($"Error restoring configuration: {ex.Message}");
      }

      switch (customIcon) {
        case "original": trayIcon.Icon = Properties.Resources.smallfan; break;
        case "custom": SetCustomIcon(); break;
        case "dynamic": UpdateDynamicIcon(); break;
      }

      AppTheme.Initialize(colorMode, trayIcon.ContextMenuStrip);
      BuildTrayMenu(trayIcon.ContextMenuStrip);
      // 延迟启动 Raw Input 监听，避免增加托盘初始化耗时
      var rawInputStartTimer = new System.Windows.Forms.Timer { Interval = 10 };
      rawInputStartTimer.Tick += (s, e) => {
        rawInputStartTimer.Stop();
        rawInputStartTimer.Dispose();
        StartTrayRawInputListener();
      };
      rawInputStartTimer.Start();

      // Initialize tooltip update timer
      tooltipUpdateTimer = new System.Timers.Timer(1000); // Set interval to 1 second (low, default)
      tooltipUpdateTimer.Elapsed += (s, e) => UpdateTooltip();
      tooltipUpdateTimer.AutoReset = true; // Ensure the timer keeps running
      tooltipUpdateTimer.Start();

      // 若监控子进程已提前取得首帧，在托盘和更新定时器就绪后立即使用缓存值刷新。
      initTray = true;
      TryRefreshInitialMonitorData();
    }

    // Explorer 未就绪或重启后，原 NIM_ADD 可能已失效；
    // Visible 先 false 再 true，强制重新向 shell 注册图标。
    static void RecreateTrayIcon() {
      if (trayIcon == null) return;
      trayIcon.Visible = false;
      trayIcon.Visible = true;
    }

    // 启动后周期性确认图标已真实注册到 shell；Shell_TrayWnd 就绪但通知区域
    // 尚未接受图标时，TaskbarCreated 可能已经广播过，只能靠自检兜底。
    static void StartTrayIconSelfCheck() {
      if (Process.GetCurrentProcess().SessionId == 0) return;
      int attempts = 0;
      var verifyTimer = new System.Windows.Forms.Timer { Interval = 15000 };
      verifyTimer.Tick += (s, e) => {
        try {
          if (!GetTrayIconRect().IsEmpty) {
            verifyTimer.Stop();
            verifyTimer.Dispose();
            return;
          }
          if (FindWindow("Shell_TrayWnd", null) == IntPtr.Zero)
            return; // shell 尚未启动，等待 TaskbarCreated 或下一轮自检
          attempts++;
          Logger.Error($"托盘图标自检未找到已注册的图标(第{attempts}次)，尝试重新添加。");
          RecreateTrayIcon();
          if (attempts >= 20) {
            verifyTimer.Stop();
            verifyTimer.Dispose();
            Logger.Error("托盘图标多次重试仍未注册成功，停止自检。");
          }
        } catch (Exception ex) {
          Logger.Error($"托盘图标自检异常: {ex}");
        }
      };
      verifyTimer.Start();
    }

    static void BuildTrayMenu(ContextMenuStrip menu) {
      menu.Items.Clear();

      menu.Closing -= TrayMenu_Closing;
      menu.Closing += TrayMenu_Closing;

      ToolStripMenuItem sysInfoMenu = new ToolStripMenuItem(Strings.SysInfo);
      ToolStripMenuItem pawnIOStateMenu = null;
      ToolStripMenuItem gpuModelMenu = null, gpuPowerLimitsMenu = null;
      ToolStripMenuItem adapterPowerMenu = null;
      ToolStripMenuItem cpuModelMenu = null;
      bool systemInfoBuilt = false;

      Task<Tuple<string, float[]>> gpuInfoTask = null;

      // pawnIOState 同时用于浮窗和监控状态显示，必须在启动阶段初始化，不能依赖菜单展开。
      Task<string> startupPawnIoStateTask = Task.Run(() => {
        if (!IsPawnIOInstalled())
          pawnIOState = Strings.SysPawnIONotInstalled;
        else
          pawnIOState = GetPawnIOState();
        return pawnIOState;
      });

      void buildSystemInfoItems() {
        sysInfoMenu.DropDownItems.Clear();
      sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem($"{Strings.SysModelName}: {deviceDisplayName}") { Enabled = false });
      sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem($"{Strings.SysModelValidation}: {Validation(deviceDisplayName)}") { Enabled = false });
      sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem($"{Strings.SysBoardProduct}: {systemSSID}") { Enabled = false });
      // BIOS 版本
      sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem($"{Strings.SysBiosVersion}: {biosVersion}") { Enabled = false });

      pawnIOStateMenu = new ToolStripMenuItem($"{Strings.SysPawnIOState}: ") { Enabled = false };
      sysInfoMenu.DropDownItems.Add(pawnIOStateMenu);

      // CPU 完整型号与启动硬件日志共享一次查询，异步填充避免阻塞菜单。
      cpuModelMenu = new ToolStripMenuItem($"{Strings.SysCpu}: --") { Enabled = false };
      sysInfoMenu.DropDownItems.Add(cpuModelMenu);
      GetSharedCpuModel().ContinueWith(task => {
        string cpuModel = task.Result;
        if (uiContext == null) return;
        uiContext.Post(_ => {
          if (cpuModelMenu != null)
            cpuModelMenu.Text = $"{Strings.SysCpu}: {cpuModel}";
        }, null);
      }, TaskContinuationOptions.ExecuteSynchronously);
      if (maxCPUTemp.HasValue) {
        sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem($"{Strings.SysCpuTjMax}: {maxCPUTemp.Value}°C") { Enabled = false });
      }

      if (hasNVIDIAGpu) {
        gpuModelMenu = new ToolStripMenuItem("GPU: ") { Enabled = false };
        sysInfoMenu.DropDownItems.Add(gpuModelMenu);
        if (maxGPUTemp.HasValue) {
          sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem($"{Strings.SysNvidiaTjMax}: {maxGPUTemp.Value}°C") { Enabled = false });
        }
        gpuPowerLimitsMenu = new ToolStripMenuItem($"{Strings.SysNvidiaPower}: --W / --W") { Enabled = false };
        sysInfoMenu.DropDownItems.Add(gpuPowerLimitsMenu);
        gpuInfoTask = Task.Run(() =>
          Tuple.Create(GetGpuModelFromNvidiaSmi(), GetGpuPowerLimits()));
        gpuInfoTask.ContinueWith(task => {
          if (task.Status != TaskStatus.RanToCompletion || uiContext == null) return;
          var info = task.Result;
          var limits = info.Item2;
          string limitsText = limits[0] == -2f ? "--W / --W" : $"{limits[0]:F0}W / {limits[1]:F0}W";
          uiContext.Post(_ => {
            gpuPowerLimitsMenu.Text = $"{Strings.SysNvidiaPower}: {limitsText}";
            gpuModelMenu.Text = "GPU: " + info.Item1;
          }, null);
        }, TaskContinuationOptions.ExecuteSynchronously);
      }
      irSensorMenu = new ToolStripMenuItem($"{Strings.SysIRSensor}: --°C") { Enabled = false };
      ambientSensorMenu = new ToolStripMenuItem($"{Strings.SysAmbient}: --°C") { Enabled = false };
      pchSensorMenu = new ToolStripMenuItem($"{Strings.SysPCH}: --°C") { Enabled = false };
      vrSensorMenu = new ToolStripMenuItem($"{Strings.SysVR}: --°C") { Enabled = false };
      sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem($"{Strings.SysKbType}: {GetKeyboardTypeName(kbType)}") { Enabled = false });
      sysInfoMenu.DropDownItems.Add(irSensorMenu);
      sysInfoMenu.DropDownItems.Add(ambientSensorMenu);
      sysInfoMenu.DropDownItems.Add(pchSensorMenu);
      sysInfoMenu.DropDownItems.Add(vrSensorMenu);
      adapterPowerMenu = new ToolStripMenuItem($"{Strings.SysAdapterPower}: ") { Enabled = false };
      sysInfoMenu.DropDownItems.Add(adapterPowerMenu);

      startupPawnIoStateTask.ContinueWith(task => {
        if (task.Status != TaskStatus.RanToCompletion || uiContext == null) return;
        uiContext.Post(_ => {
          pawnIOStateMenu.Text = $"{Strings.SysPawnIOState}: {task.Result}";
        }, null);
      }, TaskContinuationOptions.ExecuteSynchronously);
      Task.Run(() => GetAdapterPower()).ContinueWith(task => {
        if (task.Status != TaskStatus.RanToCompletion || uiContext == null) return;
        uiContext.Post(_ => {
          adapterPowerMenu.Text = $"{Strings.SysAdapterPower}: {task.Result}W";
        }, null);
      }, TaskContinuationOptions.ExecuteSynchronously);

      }

      sysInfoMenu.DropDownItems.Add(new ToolStripMenuItem("...") { Enabled = false });
      sysInfoMenu.DropDownOpening += (s, e) => {
        if (systemInfoBuilt) return;
        systemInfoBuilt = true;
        buildSystemInfoItems();
      };

      // 订阅 DropDownOpening 和 DropDownClosed 事件来控制是否更新信息
      sysInfoMenu.DropDownOpening += (s, e) => {
        if (hasNVIDIAGpu) {
          System.Threading.Tasks.Task.Run(() => {
            var limits = GetGpuPowerLimits();
            string limitsText = limits[0] == -2f ? "--W / --W" : $"{limits[0]:F0}W / {limits[1]:F0}W";
            // 更新 UI（必须在 UI 线程）
            menu.BeginInvoke(new Action(() => {
              gpuPowerLimitsMenu.Text = $"{Strings.SysNvidiaPower}: {limitsText}";
            }));
          });
        }

        System.Threading.Tasks.Task.Run(() => {
          int irTemp = GetSensorTemperature(0);
          int ambientTemp = GetSensorTemperature(1);
          int pchTemp = GetSensorTemperature(2);
          int vrTemp = GetSensorTemperature(3);
          // 更新 UI（必须在 UI 线程）
          menu.BeginInvoke(new Action(() => {
            if (irSensorMenu != null) irSensorMenu.Text = $"{Strings.SysIRSensor}: {FormatSensorTemperature(irTemp)}";
            if (ambientSensorMenu != null) ambientSensorMenu.Text = $"{Strings.SysAmbient}: {FormatSensorTemperature(ambientTemp)}";
            if (pchSensorMenu != null) pchSensorMenu.Text = $"{Strings.SysPCH}: {FormatSensorTemperature(pchTemp)}";
            if (vrSensorMenu != null) vrSensorMenu.Text = $"{Strings.SysVR}: {FormatSensorTemperature(vrTemp)}";
          }));
        });

        isSysInfoMenuOpen = true;
      };
      sysInfoMenu.DropDownClosed += (s, e) => { isSysInfoMenuOpen = false; };

      menu.Items.Add(sysInfoMenu);
      menu.Items.Add(new ToolStripSeparator());

      // ─────────────────────────────────────────────────────────────────────────
      // 预设配置
      // ─────────────────────────────────────────────────────────────────────────
      ToolStripMenuItem presetsMenu = new ToolStripMenuItem(Strings.PresetsMenu);

      presetsMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PresetNote) { Enabled = false });
      if (isCPUPowerControlSupported) {
        presetsMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PresetInternalNote) { Enabled = false });
        var extremeItem = CreateMenuItem(Strings.PresetExtreme, "presetsGroup", (s, e) => applyPresetLogic("PresetExtreme"), currentPreset == "PresetExtreme", Strings.PresetExtremeTooltip);
        extremeItem.Name = "PresetExtreme";
        presetsMenu.DropDownItems.Add(extremeItem);
        var gpuPriorityItem = CreateMenuItem(Strings.PresetGpuPriority, "presetsGroup", (s, e) => applyPresetLogic("PresetGpuPriority"), currentPreset == "PresetGpuPriority", Strings.PresetGpuPriorityTooltip);
        gpuPriorityItem.Name = "PresetGpuPriority";
        presetsMenu.DropDownItems.Add(gpuPriorityItem);
        var lightUseItem = CreateMenuItem(Strings.PresetLightUse, "presetsGroup", (s, e) => applyPresetLogic("PresetLightUse"), currentPreset == "PresetLightUse", Strings.PresetLightUseTooltip);
        lightUseItem.Name = "PresetLightUse";
        presetsMenu.DropDownItems.Add(lightUseItem);
        presetsMenu.DropDownItems.Add(new ToolStripSeparator());
      }

      var custom1Item = CreateMenuItem(presetCustom1Name, "presetsGroup", (s, e) => applyPresetLogic("PresetCustom1"), currentPreset == "PresetCustom1");
      custom1Item.Name = "PresetCustom1";
      var custom2Item = CreateMenuItem(presetCustom2Name, "presetsGroup", (s, e) => applyPresetLogic("PresetCustom2"), currentPreset == "PresetCustom2");
      custom2Item.Name = "PresetCustom2";
      var custom3Item = CreateMenuItem(presetCustom3Name, "presetsGroup", (s, e) => applyPresetLogic("PresetCustom3"), currentPreset == "PresetCustom3");
      custom3Item.Name = "PresetCustom3";
      presetsMenu.DropDownOpening += (s, e) => {
        custom1Item.Text = presetCustom1Name;
        custom2Item.Text = presetCustom2Name;
        custom3Item.Text = presetCustom3Name;
      };

      void attachRename(ToolStripMenuItem item, string presetKey) {
        var renameItem = new ToolStripMenuItem(Strings.RenamePreset);
        renameItem.Click += (s, e) => {
          Form renameForm = new Form {
            Width = 400,
            Height = 200,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            Text = Strings.RenamePresetTitle,
            StartPosition = FormStartPosition.CenterScreen
          };
          Label textLabel = new Label() { Left = 10, Top = 10, Width = 360, Text = Strings.RenamePresetPrompt };
          TextBox inputBox = new TextBox() { Left = 10, Top = 40, Width = 360, Text = item.Text };
          Button confirmation = new Button() { Text = "OK", Left = 120, Width = 140, Height = 45, Top = 80, DialogResult = DialogResult.OK };
          renameForm.Controls.Add(textLabel);
          renameForm.Controls.Add(inputBox);
          renameForm.Controls.Add(confirmation);
          renameForm.AcceptButton = confirmation;
          AppTheme.Apply(renameForm);

          if (renameForm.ShowDialog() == DialogResult.OK) {
            string result = inputBox.Text;
            if (!string.IsNullOrWhiteSpace(result) && result != presetCustom1Name && result != presetCustom2Name && result != presetCustom3Name) {
              item.Text = result;
              if (presetKey == "PresetCustom1") { presetCustom1Name = result; SaveConfig("PresetCustom1Name"); }
              if (presetKey == "PresetCustom2") { presetCustom2Name = result; SaveConfig("PresetCustom2Name"); }
              if (presetKey == "PresetCustom3") { presetCustom3Name = result; SaveConfig("PresetCustom3Name"); }
              if (currentPreset == presetKey) {
                UpdateTrayIconText();
              }
            } else if (string.IsNullOrWhiteSpace(result)) {
              MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.RenamePresetError, Strings.Error, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
          }
        };
        item.DropDownItems.Add(renameItem);
      }

      attachRename(custom1Item, "PresetCustom1");
      attachRename(custom2Item, "PresetCustom2");
      attachRename(custom3Item, "PresetCustom3");

      presetsMenu.DropDownItems.Add(custom1Item);
      presetsMenu.DropDownItems.Add(custom2Item);
      presetsMenu.DropDownItems.Add(custom3Item);

      menu.Items.Add(presetsMenu);

      menu.Items.Add(new ToolStripSeparator());
      bool isBuiltInPreset = (currentPreset == "PresetExtreme" || currentPreset == "PresetGpuPriority" || currentPreset == "PresetLightUse");

      ToolStripMenuItem fanConfigMenu = new ToolStripMenuItem(Strings.FanConfig);
      fanConfigMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.FanCurveNote) { Enabled = false });
      var silentFanItem = new ToolStripMenuItem(Strings.FanSilentMode) {
        Tag = "fanTableGroup",
        Checked = fanTable.Contains("silent"),
        ToolTipText = Strings.FanSilentTooltip
      };
      silentFanItem.MouseUp += (s, e) => {
        if (e.Button == MouseButtons.Left) {
          fanTable = "silent";
          LoadFanConfig("silent.txt");
          SaveConfig("FanTable");
          UpdateCheckedState("fanTableGroup", null, silentFanItem);
        } else if (e.Button == MouseButtons.Right) {
          ShowFanCurveEditor("silent.txt");
        }
      };
      fanConfigMenu.DropDownItems.Add(silentFanItem);
      var coolFanItem = new ToolStripMenuItem(Strings.FanCoolMode) {
        Tag = "fanTableGroup",
        Checked = fanTable.Contains("cool"),
        ToolTipText = Strings.FanCoolTooltip
      };
      coolFanItem.MouseUp += (s, e) => {
        if (e.Button == MouseButtons.Left) {
          fanTable = "cool";
          LoadFanConfig("cool.txt");
          SaveConfig("FanTable");
          UpdateCheckedState("fanTableGroup", null, coolFanItem);
        } else if (e.Button == MouseButtons.Right) {
          ShowFanCurveEditor("cool.txt");
        }
      };
      fanConfigMenu.DropDownItems.Add(coolFanItem);
      var customFanItem = new ToolStripMenuItem(Strings.FanCustomMode) {
        Tag = "fanTableGroup",
        Checked = fanTable.Contains("custom"),
        ToolTipText = Strings.FanCustomTooltip
      };
      customFanItem.MouseUp += (s, e) => {
        if (e.Button == MouseButtons.Left) {
          if (ApplyCustomFanConfig())
            UpdateCheckedState("fanTableGroup", null, customFanItem);
        } else if (e.Button == MouseButtons.Right) {
          ShowFanCurveEditor("custom.txt");
        }
      };
      fanConfigMenu.DropDownItems.Add(customFanItem);
      fanConfigMenu.DropDownItems.Add(new ToolStripSeparator());
      ToolStripMenuItem respondSpeedMenu = new ToolStripMenuItem(Strings.FanResponseSpeed);
      respondSpeedMenu.DropDownItems.Add(CreateMenuItem(Strings.FanRespRealtime, "tempSensitivityGroup", (s, e) => {
        tempSensitivity = "realtime";
        respondSpeed = 1;
        SaveConfig("TempSensitivity");
      }, false));
      respondSpeedMenu.DropDownItems.Add(CreateMenuItem(Strings.FanRespHigh, "tempSensitivityGroup", (s, e) => {
        tempSensitivity = "high";
        respondSpeed = 0.4f;
        SaveConfig("TempSensitivity");
      }, true));
      respondSpeedMenu.DropDownItems.Add(CreateMenuItem(Strings.FanRespMedium, "tempSensitivityGroup", (s, e) => {
        tempSensitivity = "medium";
        respondSpeed = 0.1f;
        SaveConfig("TempSensitivity");
      }, false));
      respondSpeedMenu.DropDownItems.Add(CreateMenuItem(Strings.FanRespLow, "tempSensitivityGroup", (s, e) => {
        tempSensitivity = "low";
        respondSpeed = 0.04f;
        SaveConfig("TempSensitivity");
      }, false));
      fanConfigMenu.DropDownItems.Add(respondSpeedMenu);

      // 高温自动保护开关
      ToolStripMenuItem autoFanProtectMenu = new ToolStripMenuItem(Strings.FanAutoProtect);
      autoFanProtectMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.FanAutoProtectNote) { Enabled = false });
      autoFanProtectMenu.DropDownItems.Add(CreateMenuItem(Strings.FanAutoProtectOn, "autoFanProtectGroup", (s, e) => {
        autoFanProtect = "on";
        SaveConfig("AutoFanProtect");
      }, autoFanProtect == "on"));
      autoFanProtectMenu.DropDownItems.Add(CreateMenuItem(Strings.FanAutoProtectOff, "autoFanProtectGroup", (s, e) => {
        autoFanProtect = "off";
        SaveConfig("AutoFanProtect");
      }, autoFanProtect == "off"));
      fanConfigMenu.DropDownItems.Add(autoFanProtectMenu);

      menu.Items.Add(fanConfigMenu);

      ToolStripMenuItem fanControlMenu = new ToolStripMenuItem(Strings.FanControl);
      if (isFanCleanSupported || isFanLegacyCleanSupported) {
        string menuText = Strings.CleanCreekMenuItem;
        if (!isFanCleanSupported && isFanLegacyCleanSupported)
          menuText = Strings.CleanCreekLegacyMenuItem;
        fanControlMenu.DropDownItems.Add(CreateMenuItem(menuText, null, (s, e) => {
          if (MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.CleanCreekConfirmMessage, Strings.CleanCreekTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK) {
            Logger.Info($"CleanCreek start: mode={fanControl}, path={(isFanCleanSupported ? "new" : "legacy")}");
            fanControlMenu.Enabled = false;
            if (isFanCleanSupported) {
              SetMaxFanSpeedOff();
              fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
              // 准备开始清洁
              Action start = () => {
                SetFanLevel(platformSettings.CleanCreekCpuFanSpeed, platformSettings.CleanCreekGpuFanSpeed, Is3FanNb, true);
              };
              Action stop = () => StopCleanCreekAndRestore(fanControlMenu, false);
              // 显示进度窗体，持续时间从配置读取（单位毫秒）
              StartCleanCreekWithProgress(platformSettings.CleanCreekDuration, Strings.CleanCreekTitle, start, stop);
            } else if (isFanLegacyCleanSupported) {
              SetMaxFanSpeedOff();
              fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
              Action start = () => SetLegacyCleanCreek(true);
              Action stop = () => StopCleanCreekAndRestore(fanControlMenu, true);
              StartCleanCreekWithProgress(platformSettings.CleanCreekDuration, Strings.CleanCreekTitle, start, stop);
            }
          }
        }, false));
        fanControlMenu.DropDownItems.Add(new ToolStripSeparator());
      }
      fanControlMenu.DropDownItems.Add(CreateMenuItem(Strings.FanAuto, "fanControlGroup", (s, e) => {
        fanControl = "auto";
        SetMaxFanSpeedOff();
        fanControlTimer.Change(0, 1000);
        SaveConfig("FanControl");
      }, true));
      fanControlMenu.DropDownItems.Add(CreateMenuItem(Strings.FanMax, "fanControlGroup", (s, e) => {
        fanControl = "max";
        SetMaxFanSpeedOn();
        fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
        SaveConfig("FanControl");
      }, false));
      fanControlMenu.DropDownItems.Add(CreateMenuItem(Strings.SetFanSpeedSlider, "fanControlGroup", (s, e) => { }, false));
      fanTrackBar = new ToolStripTrackBar();
      fanTrackBar.Minimum = 0;
      fanTrackBar.Maximum = platformMaxFanSpeed > 0 ? (int)(platformMaxFanSpeed * 1.1 / 100) : 64;
      fanTrackBar.Value = fanTrackBar.Maximum / 2;
      fanTrackBar.TickFrequency = fanTrackBar.Maximum - fanTrackBar.Minimum;
      fanTrackBar.Width = 800;

      fanValueLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{fanTrackBar.Value * 100} RPM")) { Enabled = false };

      fanTrackBar.ValueChanged += (sender, e) => {
        fanControl = fanTrackBar.Value * 100 + " RPM";
        fanValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{fanTrackBar.Value * 100} RPM");
        fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
        SetFanLevel((byte)fanTrackBar.Value, (byte)fanTrackBar.Value, Is3FanNb);
        SaveConfig("FanControl");
        UpdateCheckedState("fanControlGroup", Strings.SetFanSpeedSlider);
      };

      fanTrackBar.MouseDown += (sender, e) => {
        SetMaxFanSpeedOff();
        fanControlTimer.Change(Timeout.Infinite, Timeout.Infinite);
        SetFanLevel((byte)fanTrackBar.Value, (byte)fanTrackBar.Value, Is3FanNb);
        UpdateCheckedState("fanControlGroup", Strings.SetFanSpeedSlider);
      };

      fanTrackBar.MouseUp += (sender, e) => {
        SaveConfig("FanControl");
      };

      fanControlMenu.DropDownItems.Add(fanTrackBar);
      fanControlMenu.DropDownItems.Add(fanValueLabel);
      menu.Items.Add(fanControlMenu);

      performanceControlMenu = new ToolStripMenuItem(Strings.PerfControl);
      // 图形模式
      if (supportHotSwitch && nvidiaApiAvailable) {
        if (NvGraphicsMode == GraphicsSwitcherMode.Optimus || NvGraphicsMode == GraphicsSwitcherMode.Hybrid) {
          var hotSwitchItem = CreateMenuItem(Strings.HotSwitch, null, (s, e) => {
            if (NvApiWrapper.NVAPI_SYS_UIControl(true) != 0)
              MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.DdsInitFail, Strings.Warning, MessageBoxButtons.OK, MessageBoxIcon.Warning);
          }, false);
          hotSwitchItem.CheckOnClick = false;
          performanceControlMenu.DropDownItems.Add(hotSwitchItem);
        }
      }
      ToolStripMenuItem graphicsModeControlMenu = null;
      if (hasNVIDIAGpu) {
        byte supportedGfxModes = GetSupportedGfxModes();

        if (supportedGfxModes != 0) {
          graphicsModeControlMenu = new ToolStripMenuItem(Strings.GraphicsMode);
          graphicsModeControlMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.GfxOnlyInternal) { Enabled = false });
          graphicsModeControlMenu.DropDownItems.Add(new ToolStripSeparator());
          bool supportsUMA = (supportedGfxModes & 0x01) != 0;
          bool supportsHybrid = (supportedGfxModes & 0x02) != 0;
          bool supportsDiscrete = (supportedGfxModes & 0x04) != 0;
          bool supportsDDS = (supportedGfxModes & 0x08) != 0;
          if (supportsDDS || NvGraphicsMode == GraphicsSwitcherMode.Optimus) {
            graphicsModeControlMenu.DropDownItems.Add(CreateMenuItem("NVIDIA Advanced Optimus", "graphicsModeGroup", (s, e) => {
              if (SetGfxMode(GraphicsSwitcherMode.Optimus))
                MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxSwitchedTo("NVIDIA Advanced Optimus"), Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
              else {
                SetGfxMode(NvGraphicsMode);
                MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxUnsupported, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
              }
            }, NvGraphicsMode == GraphicsSwitcherMode.Optimus));
          }
          if (supportsDiscrete || NvGraphicsMode == GraphicsSwitcherMode.Discrete) {
            graphicsModeControlMenu.DropDownItems.Add(CreateMenuItem("Discrete", "graphicsModeGroup", (s, e) => {
              if (SetGfxMode(GraphicsSwitcherMode.Discrete))
                MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxSwitchedTo("Discrete"), Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
              else {
                SetGfxMode(NvGraphicsMode);
                MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxUnsupported, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
              }
            }, NvGraphicsMode == GraphicsSwitcherMode.Discrete));
          }
          if (supportsUMA || NvGraphicsMode == GraphicsSwitcherMode.UMAMode) {
            graphicsModeControlMenu.DropDownItems.Add(CreateMenuItem("UMA", "graphicsModeGroup", (s, e) => {
              if (MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxUMAConfirm, Strings.GfxUMATitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) {
                if (SetGfxMode(GraphicsSwitcherMode.UMAMode))
                  MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxSwitchedTo("UMA"), Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
                else {
                  SetGfxMode(NvGraphicsMode);
                  MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxUnsupported, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
              }
            }, NvGraphicsMode == GraphicsSwitcherMode.UMAMode));
          }
          if (supportsHybrid || NvGraphicsMode == GraphicsSwitcherMode.Hybrid) {
            graphicsModeControlMenu.DropDownItems.Add(CreateMenuItem("Hybrid", "graphicsModeGroup", (s, e) => {
              if (SetGfxMode(GraphicsSwitcherMode.Hybrid))
                MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxSwitchedTo("Hybrid"), Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
              else {
                SetGfxMode(NvGraphicsMode);
                MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GfxUnsupported, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Information);
              }
            }, NvGraphicsMode == GraphicsSwitcherMode.Hybrid));
          }
        }
      }
      if (graphicsModeControlMenu != null) {
        performanceControlMenu.DropDownItems.Add(graphicsModeControlMenu);
        graphicsModeControlMenu.DropDownOpening += (s, e) => {
          if (hasNVIDIAGpu) {
            var nvMode = GetGfxMode();
            string chk;
            switch (nvMode) {
              case GraphicsSwitcherMode.Discrete: chk = "Discrete"; break;
              case GraphicsSwitcherMode.Optimus: chk = "NVIDIA Advanced Optimus"; break;
              case GraphicsSwitcherMode.UMAMode: chk = "UMA"; break;
              default: chk = "Hybrid"; break;
            }
            UpdateCheckedState("graphicsModeGroup", chk);
          }
        };
      }
      if (hasNVIDIAGpu) {
        ToolStripMenuItem gpuAppsMenu = new ToolStripMenuItem(Strings.GpuAppsMenu);
        gpuAppsMenu.DropDownOpening += (s, e) => {
          gpuAppsMenu.DropDownItems.Clear();
          var apps = GetGpuApps();
          if (apps.Count == 0) {
            gpuAppsMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.GpuAppsNone) { Enabled = false });
          } else {
            foreach (var app in apps) {
              var appItem = new ToolStripMenuItem($"{app.ProcessName} (PID: {app.ProcessId})");
              appItem.Click += (sender, args) => {
                if (MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GpuCloseConfirm(app.ProcessName), Strings.GpuCloseTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) {
                  try {
                    Process.GetProcessById(app.ProcessId).Kill();
                  } catch (Exception ex) {
                    MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GpuCloseError(ex.Message), Strings.Error, MessageBoxButtons.OK, MessageBoxIcon.Error);
                  }
                }
              };
              gpuAppsMenu.DropDownItems.Add(appItem);
            }
          }
        };
        performanceControlMenu.DropDownItems.Add(gpuAppsMenu);

        ToolStripMenuItem restartGpuMenu = new ToolStripMenuItem(Strings.GpuRestartMenu);
        restartGpuMenu.ToolTipText = Strings.GpuRestartTooltip;
        restartGpuMenu.Click += (s, e) => {
          if (MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.GpuRestartConfirm, Strings.GpuRestartTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) {
            Task.Run(() => RestartGpu());
          }
        };
        performanceControlMenu.DropDownItems.Add(restartGpuMenu);
      }
      performanceControlMenu.DropDownItems.Add(new ToolStripSeparator()); // Separator between groups
      //ToolStripMenuItem pl4Menu = new ToolStripMenuItem("PL4");
      //pl4Menu.DropDownItems.Add(CreateMenuItem("不设置", "pl4PowerGroup", (s, e) => {
      //  powerLimit4 = "null";
      //  SaveConfig("PL4Power");
      //}, true));
      //pl4Menu.DropDownItems.Add(CreateMenuItem("最大", "pl4PowerGroup", (s, e) => {
      //  powerLimit4 = "max";
      //  if (isTwoBytePL4) {
      //    SetPL4DoubleByte(500);
      //  } else {
      //    SetCpuPowerLimit4(254);
      //  }
      //  SaveConfig("PL4Power");
      //}, false));
      //int doubleFactor = isTwoBytePL4 ? 2 : 1;
      //for (int power = 40; power <= 240 * doubleFactor; power += 20 * doubleFactor) {
      //  int currentPower = power;
      //  pl4Menu.DropDownItems.Add(CreateMenuItem(currentPower + " W", "pl4PowerGroup", (s, e) => {
      //    powerLimit4 = currentPower + " W";
      //    if (isTwoBytePL4) {
      //      SetPL4DoubleByte((ushort)currentPower);
      //    } else {
      //      SetCpuPowerLimit4((byte)currentPower);
      //    }
      //    SaveConfig("PL4Power");
      //  }, false));
      //}
      //performanceControlMenu.DropDownItems.Add(pl4Menu);
      BuildIccMaxMenu();
      if (IsLoadLineSupported()) {
        ToolStripMenuItem acLoadLineMenu = new ToolStripMenuItem(Strings.AcLoadLineMenu);
        acLoadLineMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "acLoadLineGroup", (s, e) => {
          acLoadline = "null";
          SaveConfig("AcLoadLine");
        }, true));
        int maxSupportedLevel = GetLoadLineSupportLevels();
        for (int level = 1; level <= maxSupportedLevel; level++) {
          int currentLevel = level;
          string displayText = (180 - 10 * currentLevel).ToString();
          acLoadLineMenu.DropDownItems.Add(CreateMenuItem(displayText, "acLoadLineGroup", (s, e) => {
            acLoadline = currentLevel.ToString();
            SetLoadLine(currentLevel);
            SaveConfig("AcLoadLine");
          }, false));
        }
        performanceControlMenu.DropDownItems.Add(acLoadLineMenu);
      }

      if (isCPUPowerControlSupported) {
        ToolStripMenuItem cpuPowerMenu = new ToolStripMenuItem(Strings.CpuPowerMenu);

        cpuPowerMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PerfCpuPowerTip) { Enabled = false });
        cpuPowerMenu.DropDownItems.Add(new ToolStripSeparator());
        cpuPowerMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "cpuPowerGroup", (s, e) => {
          cpuPower = "null";
          SaveConfig("CpuPower");
        }, true));
        // 添加提示（只读）
        ToolStripMenuItem cpuPowerSliderItem = CreateMenuItem(Strings.SetCpuPowerSlider, "cpuPowerGroup", (s, e) => { }, false);
        cpuPowerMenu.DropDownItems.Add(cpuPowerSliderItem);

        // 创建滑块项
        cpuPowerTrackBar = new ToolStripTrackBar();
        cpuPowerTrackBar.Minimum = 10;
        cpuPowerTrackBar.Maximum = 254;
        if (platformSettings != null) {
          cpuPowerTrackBar.Value = platformSettings.NbPL1UpperBoundPerformance > 0 ? platformSettings.NbPL1UpperBoundPerformance : 100;
        } else {
          cpuPowerTrackBar.Value = 100;
        }
        cpuPowerTrackBar.TickFrequency = cpuPowerTrackBar.Maximum - cpuPowerTrackBar.Minimum;     // 设置刻度间隔
        cpuPowerTrackBar.Width = 800;           // 设置宿主宽度，内部控件会自动填充

        // 显示当前值的只读标签
        cpuPowerValueLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{cpuPowerTrackBar.Value} W")) { Enabled = false };

        // 滑块值改变时更新标签并应用设置
        cpuPowerTrackBar.ValueChanged += (sender, e) => {
          int val = cpuPowerTrackBar.Value;
          cpuPowerValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{val} W");
          cpuPower = cpuPowerTrackBar.Value + " W";
          if (isCPUPowerControlSupported)
            SetCpuPowerLimit((byte)cpuPowerTrackBar.Value);
          SaveConfig("CpuPower");
          UpdateCheckedState("cpuPowerGroup", Strings.SetCpuPowerSlider);
        };

        // 鼠标松开
        cpuPowerTrackBar.MouseUp += (sender, e) => {
          cpuPower = cpuPowerTrackBar.Value + " W";
          if (isCPUPowerControlSupported)
            SetCpuPowerLimit((byte)cpuPowerTrackBar.Value);
          SaveConfig("CpuPower");
          UpdateCheckedState("cpuPowerGroup", Strings.SetCpuPowerSlider);
        };

        cpuPowerMenu.DropDownItems.Add(cpuPowerTrackBar);
        cpuPowerMenu.DropDownItems.Add(cpuPowerValueLabel);
        performanceControlMenu.DropDownItems.Add(cpuPowerMenu);
      }

      BuildCpuVoltageMenu();

      ToolStripMenuItem gpuPowerMenu = new ToolStripMenuItem(Strings.GpuPowerControlMenu);
      ToolStripMenuItem tgpMenu = new ToolStripMenuItem("Tgp");
      tgpMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PerfTgpTip) { Enabled = false });
      tgpMenu.DropDownItems.Add(new ToolStripSeparator());
      tgpMenu.DropDownItems.Add(CreateMenuItem(Strings.Enable, "tgpPowerGroup", (s, e) => {
        tgpPower = "on";
        SetGpuPowerState(true, ppabPower == "on", dState == "normal" ? 1 : 2);
        SaveConfig("TgpPower");
      }, true));
      tgpMenu.DropDownItems.Add(CreateMenuItem(Strings.Disable, "tgpPowerGroup", (s, e) => {
        tgpPower = "off";
        SetGpuPowerState(false, ppabPower == "on", dState == "normal" ? 1 : 2);
        SaveConfig("TgpPower");
      }, false));
      gpuPowerMenu.DropDownItems.Add(tgpMenu);

      ToolStripMenuItem ppabMenu = new ToolStripMenuItem("Ppab");
      ppabMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PerfPpabTip) { Enabled = false });
      ppabMenu.DropDownItems.Add(new ToolStripSeparator());
      ppabMenu.DropDownItems.Add(CreateMenuItem(Strings.Enable, "ppabPowerGroup", (s, e) => {
        ppabPower = "on";
        SetGpuPowerState(tgpPower == "on", true, dState == "normal" ? 1 : 2);
        SaveConfig("PpabPower");
      }, true));
      ppabMenu.DropDownItems.Add(CreateMenuItem(Strings.Disable, "ppabPowerGroup", (s, e) => {
        ppabPower = "off";
        SetGpuPowerState(tgpPower == "on", false, dState == "normal" ? 1 : 2);
        SaveConfig("PpabPower");
      }, false));
      gpuPowerMenu.DropDownItems.Add(ppabMenu);

      if (platformSettings != null && platformSettings.TppSupport) {
        ToolStripMenuItem tppMenu = new ToolStripMenuItem(Strings.PpabPowerMenu);
        tppMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PerfTppTip) { Enabled = false });
        tppMenu.DropDownItems.Add(new ToolStripSeparator());
        tppMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "tppPowerGroup", (s, e) => {
          tppPower = "null";
          SaveConfig("TppPower");
        }, true));
        tppMenu.DropDownItems.Add(CreateMenuItem(Strings.SetTppSlider, "tppPowerGroup", (s, e) => { }, false));
        tppTrackBar = new ToolStripTrackBar();
        tppTrackBar.Minimum = 20;
        tppTrackBar.Maximum = 254;
        tppTrackBar.Value = platformSettings != null ? platformSettings.TppMaxValue : 60;
        tppTrackBar.TickFrequency = tppTrackBar.Maximum - tppTrackBar.Minimum;
        tppTrackBar.Width = 800;

        tppValueLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{tppTrackBar.Value} W")) { Enabled = false };

        tppTrackBar.ValueChanged += (sender, e) => {
          tppValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{tppTrackBar.Value} W");
          tppPower = tppTrackBar.Value + " W";
          SetConcurrentTdp((byte)tppTrackBar.Value);
          SaveConfig("TppPower");
          UpdateCheckedState("tppPowerGroup", Strings.SetTppSlider);
        };

        tppTrackBar.MouseUp += (sender, e) => {
          tppPower = tppTrackBar.Value + " W";
          SetConcurrentTdp((byte)tppTrackBar.Value);
          SaveConfig("TppPower");
          UpdateCheckedState("tppPowerGroup", Strings.SetTppSlider);
        };

        tppMenu.DropDownItems.Add(tppTrackBar);
        tppMenu.DropDownItems.Add(tppValueLabel);
        gpuPowerMenu.DropDownItems.Add(tppMenu);
      }

      ToolStripMenuItem dStateMenu = new ToolStripMenuItem(Strings.DStateSubMenu);
      dStateMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PerfDStateTip) { Enabled = false });
      dStateMenu.DropDownItems.Add(new ToolStripSeparator());
      dStateMenu.DropDownItems.Add(CreateMenuItem(Strings.Standard, "dStateGroup", (s, e) => {
        dState = "normal";
        SetGpuPowerState(tgpPower == "on", ppabPower == "on", 1);
        SaveConfig("DState");
      }, true));
      dStateMenu.DropDownItems.Add(CreateMenuItem(Strings.LowPower, "dStateGroup", (s, e) => {
        dState = "low";
        SetGpuPowerState(tgpPower == "on", ppabPower == "on", 2);
        SaveConfig("DState");
      }, false));
      gpuPowerMenu.DropDownItems.Add(dStateMenu);

      performanceControlMenu.DropDownItems.Add(gpuPowerMenu);
      if (hasNVIDIAGpu) {
        ToolStripMenuItem gpuCoreOverclockMenu = new ToolStripMenuItem(Strings.GpuCoreOverclock);
        gpuCoreOverclockMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "gpuCoreOverclockGroup", (s, e) => {
          gpuCoreOverclock = -1;
          Task.Run(() => SetCoreClockOffset(0));
          SaveConfig("GpuCoreOverclock");
        }, true));
        gpuCoreOverclockMenu.DropDownItems.Add(CreateMenuItem(Strings.SetGpuCoreOverclockSlider, "gpuCoreOverclockGroup", (s, e) => { }, false));
        gpuCoreOverclockTrackBar = new ToolStripTrackBar();
        gpuCoreOverclockTrackBar.Minimum = 0;
        gpuCoreOverclockTrackBar.Maximum = 18;
        gpuCoreOverclockTrackBar.Value = gpuCoreOverclock >= 0 ? Math.Max(0, Math.Min(18, gpuCoreOverclock / 15)) : 0;
        gpuCoreOverclockTrackBar.TickFrequency = gpuCoreOverclockTrackBar.Maximum - gpuCoreOverclockTrackBar.Minimum;
        gpuCoreOverclockTrackBar.Width = 800;
        gpuCoreOverclockValueLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{gpuCoreOverclockTrackBar.Value * 15} MHz")) { Enabled = false };
        gpuCoreOverclockTrackBar.ValueChanged += (sender, e) => {
          int val = gpuCoreOverclockTrackBar.Value * 15;
          gpuCoreOverclockValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{val} MHz");
          gpuCoreOverclock = gpuCoreOverclockTrackBar.Value * 15;
          Task.Run(() => SetCoreClockOffset(gpuCoreOverclock));
          SaveConfig("GpuCoreOverclock");
          UpdateCheckedState("gpuCoreOverclockGroup", Strings.SetGpuCoreOverclockSlider);
        };
        gpuCoreOverclockTrackBar.MouseUp += (sender, e) => {
          gpuCoreOverclock = gpuCoreOverclockTrackBar.Value * 15;
          Task.Run(() => SetCoreClockOffset(gpuCoreOverclock));
          SaveConfig("GpuCoreOverclock");
          UpdateCheckedState("gpuCoreOverclockGroup", Strings.SetGpuCoreOverclockSlider);
        };
        gpuCoreOverclockMenu.DropDownItems.Add(gpuCoreOverclockTrackBar);
        gpuCoreOverclockMenu.DropDownItems.Add(gpuCoreOverclockValueLabel);
        performanceControlMenu.DropDownItems.Add(gpuCoreOverclockMenu);

        ToolStripMenuItem gpuMemoryOverclockMenu = new ToolStripMenuItem(Strings.GpuMemoryOverclock);
        gpuMemoryOverclockMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "gpuMemoryOverclockGroup", (s, e) => {
          gpuMemoryOverclock = -1;
          Task.Run(() => SetMemoryClockOffset(0));
          SaveConfig("GpuMemoryOverclock");
        }, true));
        gpuMemoryOverclockMenu.DropDownItems.Add(CreateMenuItem(Strings.SetGpuMemoryOverclockSlider, "gpuMemoryOverclockGroup", (s, e) => { }, false));
        gpuMemoryOverclockTrackBar = new ToolStripTrackBar();
        gpuMemoryOverclockTrackBar.Minimum = 0;
        gpuMemoryOverclockTrackBar.Maximum = 16;
        gpuMemoryOverclockTrackBar.Value = gpuMemoryOverclock >= 0 ? Math.Max(0, Math.Min(16, gpuMemoryOverclock / 100)) : 0;
        gpuMemoryOverclockTrackBar.TickFrequency = gpuMemoryOverclockTrackBar.Maximum - gpuMemoryOverclockTrackBar.Minimum;
        gpuMemoryOverclockTrackBar.Width = 800;
        gpuMemoryOverclockValueLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{gpuMemoryOverclockTrackBar.Value * 100} MHz")) { Enabled = false };
        gpuMemoryOverclockTrackBar.ValueChanged += (sender, e) => {
          int val = gpuMemoryOverclockTrackBar.Value * 100;
          gpuMemoryOverclockValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{val} MHz");
          gpuMemoryOverclock = gpuMemoryOverclockTrackBar.Value * 100;
          Task.Run(() => SetMemoryClockOffset(gpuMemoryOverclock));
          SaveConfig("GpuMemoryOverclock");
          UpdateCheckedState("gpuMemoryOverclockGroup", Strings.SetGpuMemoryOverclockSlider);
        };
        gpuMemoryOverclockTrackBar.MouseUp += (sender, e) => {
          gpuMemoryOverclock = gpuMemoryOverclockTrackBar.Value * 100;
          Task.Run(() => SetMemoryClockOffset(gpuMemoryOverclock));
          SaveConfig("GpuMemoryOverclock");
          UpdateCheckedState("gpuMemoryOverclockGroup", Strings.SetGpuMemoryOverclockSlider);
        };
        gpuMemoryOverclockMenu.DropDownItems.Add(gpuMemoryOverclockTrackBar);
        gpuMemoryOverclockMenu.DropDownItems.Add(gpuMemoryOverclockValueLabel);
        performanceControlMenu.DropDownItems.Add(gpuMemoryOverclockMenu);

        ToolStripMenuItem gpuClockMenu = new ToolStripMenuItem(Strings.GpuClockMenu);
        gpuClockMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.GraphicsBoostClockTip(graphicsBoostClock)) { Enabled = false });
        gpuClockMenu.DropDownItems.Add(CreateMenuItem(Strings.Unlimited, "gpuClockGroup", (s, e) => {
          gpuClock = 0;
          Task.Run(() => SetGPUClockReset());
          SaveConfig("GpuClock");
        }, true));
        gpuClockMenu.DropDownItems.Add(CreateMenuItem(Strings.SetGpuClockSlider, "gpuClockGroup", (s, e) => { }, false));
        gpuClockTrackBar = new ToolStripTrackBar();
        // 1 tick = 10 MHz；21..63 = 210..630 MHz；默认档 150 = 1500 MHz
        const int minTick = 21, safeMaxTick = 63, defaultTick = 150;
        gpuClockTrackBar.Minimum = minTick;
        int maxValue = graphicsBoostClock > 0 ? (graphicsBoostClock + 300) / 10 : safeMaxTick; // 探测失败回退安全上限 630 MHz
        if (maxValue < minTick) maxValue = minTick;
        gpuClockTrackBar.Maximum = maxValue;
        gpuClockTrackBar.Value = Math.Min(defaultTick, maxValue);
        gpuClockTrackBar.TickFrequency = gpuClockTrackBar.Maximum - gpuClockTrackBar.Minimum;
        gpuClockTrackBar.Width = 800;

        gpuClockValueLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{gpuClockTrackBar.Value * 10} MHz")) { Enabled = false };

        gpuClockTrackBar.MouseDown += (sender, e) => {
          gpuClock = gpuClockTrackBar.Value * 10;
          Task.Run(() => SetGPUClockLimit(gpuClock));
          SaveConfig("GpuClock");
          UpdateCheckedState("gpuClockGroup", Strings.SetGpuClockSlider);
        };

        gpuClockTrackBar.ValueChanged += (sender, e) => {
          gpuClock = gpuClockTrackBar.Value * 10;
          Task.Run(() => SetGPUClockLimit(gpuClock));
          gpuClockValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{gpuClockTrackBar.Value * 10} MHz");
          SaveConfig("GpuClock");
          UpdateCheckedState("gpuClockGroup", Strings.SetGpuClockSlider);
        };

        gpuClockTrackBar.MouseUp += (sender, e) => {
          gpuClock = gpuClockTrackBar.Value * 10;
          Task.Run(() => SetGPUClockLimit(gpuClock));
          SaveConfig("GpuClock");
          UpdateCheckedState("gpuClockGroup", Strings.SetGpuClockSlider);
        };

        gpuClockMenu.DropDownItems.Add(gpuClockTrackBar);
        gpuClockMenu.DropDownItems.Add(gpuClockValueLabel);
        performanceControlMenu.DropDownItems.Add(gpuClockMenu);

        if (nvidiaApiAvailable) {
          InitFrameRateMap();
          ToolStripMenuItem maxFrameRateMenu = new ToolStripMenuItem(Strings.MaxFrameRateMenu);
          maxFrameRateMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PerfMaxFrameRateTip) { Enabled = false });
          maxFrameRateMenu.DropDownItems.Add(CreateMenuItem(Strings.NotSet, "maxFrameRateGroup", (s, e) => {
            maxFrameRate = -1;
            Task.Run(() => NvApiWrapper.NVAPI_SetMaxFrameRate(0));
            SaveConfig("MaxFrameRate");
          }, true));
          maxFrameRateMenu.DropDownItems.Add(CreateMenuItem(Strings.SetMaxFrameRateSlider, "maxFrameRateGroup", (s, e) => { }, false));
          maxFrameRateTrackBar = new ToolStripTrackBar();
          maxFrameRateTrackBar.Minimum = 0;
          maxFrameRateTrackBar.Maximum = Math.Max(0, frameRateMap.Count - 1);
          maxFrameRateTrackBar.Value = maxFrameRateTrackBar.Maximum;
          maxFrameRateTrackBar.TickFrequency = maxFrameRateTrackBar.Maximum - maxFrameRateTrackBar.Minimum;
          maxFrameRateTrackBar.Width = 800;

          maxFrameRateValueLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{IndexToFrameRate(maxFrameRateTrackBar.Value)} FPS")) { Enabled = false };

          maxFrameRateTrackBar.MouseDown += (sender, e) => {
            maxFrameRate = IndexToFrameRate(maxFrameRateTrackBar.Value);
            System.Threading.Tasks.Task.Run(() => NvApiWrapper.NVAPI_SetMaxFrameRate(maxFrameRate));
            SaveConfig("MaxFrameRate");
            UpdateCheckedState("maxFrameRateGroup", Strings.SetMaxFrameRateSlider);
          };

          maxFrameRateTrackBar.ValueChanged += (sender, e) => {
            maxFrameRate = IndexToFrameRate(maxFrameRateTrackBar.Value);
            Task.Run(() => NvApiWrapper.NVAPI_SetMaxFrameRate(maxFrameRate));
            SaveConfig("MaxFrameRate");
            if (maxFrameRate > 0) {
              maxFrameRateValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{IndexToFrameRate(maxFrameRateTrackBar.Value)} FPS");
            } else {
              maxFrameRateValueLabel.Text = string.Format(Strings.CurrentSliderValueTemp, Strings.Unlimited);
            }
            UpdateCheckedState("maxFrameRateGroup", Strings.SetMaxFrameRateSlider);
          };

          maxFrameRateTrackBar.MouseUp += (sender, e) => {
            maxFrameRate = IndexToFrameRate(maxFrameRateTrackBar.Value);
            System.Threading.Tasks.Task.Run(() => NvApiWrapper.NVAPI_SetMaxFrameRate(maxFrameRate));
            SaveConfig("MaxFrameRate");
            UpdateCheckedState("maxFrameRateGroup", Strings.SetMaxFrameRateSlider);
          };

          maxFrameRateMenu.DropDownItems.Add(maxFrameRateTrackBar);
          maxFrameRateMenu.DropDownItems.Add(maxFrameRateValueLabel);
          performanceControlMenu.DropDownItems.Add(maxFrameRateMenu);
        }

        ToolStripMenuItem DBMenu = new ToolStripMenuItem(Strings.DbVersionMenu);
        if (platformSettings != null && platformSettings.TppSupport) {
          DBMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.PerfDbTip) { Enabled = false });
          DBMenu.DropDownItems.Add(new ToolStripSeparator());
        }
        DBMenu.DropDownItems.Add(CreateMenuItem(Strings.DbUnlocked, "DBGroup", (s, e) => { }, false, Strings.PerfDbUnlockTooltip));
        DBMenu.DropDownItems.Add(CreateMenuItem(Strings.DbNormal, "DBGroup", (s, e) => {
          DBVersion = 2;
          countDB = 0;
          performanceControlMenu.Enabled = true;
          performanceControlMenu.ToolTipText = "";
          //ChangeDBVersion(DBVersion);

          ChangeDBState(true);
          SaveConfig("DBVersion");
        }, true, Strings.PerfDbNormalTooltip));
        performanceControlMenu.DropDownItems.Add(DBMenu);
      }
      menu.Items.Add(performanceControlMenu);

      // ---- 灯光控制 ----
      if (kbType >= 0) {
        NotebookLightingRuntime lightingRuntime = NotebookLightingRuntime.Current;
        bool lightingRuntimeReady = lightingRuntime.Initialize(deviceType.ToString(), systemSSID, cycleNumber.ToString(),
          true, supportLightbar, kbType == NbKeyboardLightingType.RgbPerKey, (int)kbType);
        Task<LightingResult> lightingStartupRestore = null;
        if (lightingRuntimeReady) {
          lightingStartupRestore = Task.Run(async () => {
            if (kbType == NbKeyboardLightingType.RgbPerKey && !lightingRuntime.IsPerKeySupported) {
              LightingResult dynamicResult = await lightingRuntime.InitializeDynamicPerKeyAsync();
              if (!dynamicResult.Success && !dynamicResult.Cancelled)
                Logger.Info("[WARN] 通用逐键初始化：" + dynamicResult.Message);
            }
            if (lightingRuntime.IsPerKeySupported && lightingRuntime.Device.SupportsKeyboardLanguage) {
              LightingResult languageResult = await lightingRuntime.InitializeKeyboardLanguageAsync();
              if (!languageResult.Success && !languageResult.Cancelled)
                Logger.Info("[WARN] 键盘语言布局初始化：" + languageResult.Message);
            }
            return await lightingRuntime.RestoreOnStartupAsync();
          });
          lightingStartupRestore.ContinueWith(t => {
            LightingResult result = t.Status == TaskStatus.RanToCompletion ? t.Result : LightingResult.Fail("启动恢复异常。");
            if (!result.Success && !result.Cancelled)
              Logger.Info("[WARN] 笔记本灯效启动恢复：" + result.Message);
          });
        }
        byte brightness = lightingRuntimeReady ? (byte)Math.Min(255, lightingRuntime.GetZoneBrightness(ZoneLightingTarget.Keyboard)) : (byte)0;
        ToolStripMenuItem lightingControlMenu = new ToolStripMenuItem(Strings.LightingControl);
        ToolStripMenuItem brightnessItem = null;
        ToolStripMenuItem normalOnItem = null, normalOffItem = null;
        void UpdateNormalSwitchChecks() {
          if (kbType != NbKeyboardLightingType.Normal || !lightingRuntimeReady) return;
          int savedBrightness = lightingRuntime.GetZoneBrightness(ZoneLightingTarget.Keyboard);
          bool unset = lightingRuntime.IsLightingUnset;
          if (normalOnItem != null) normalOnItem.Checked = NotebookLightingRuntime.ShouldCheckNormalBacklightOption(unset, savedBrightness, 228);
          if (normalOffItem != null) normalOffItem.Checked = NotebookLightingRuntime.ShouldCheckNormalBacklightOption(unset, savedBrightness, 100);
        }
        string FormatHardwareBrightness(int value) {
          string text = kbType == NbKeyboardLightingType.Normal
            ? NotebookLightingRuntime.FormatNormalBacklightStatus(value)
            : $"{Strings.LightingBrightnessStatus}: {(value >= 0 ? value + "%" : Strings.LightingStatusUnknown)}";
          return Strings.LightingHardwareStatus + " · " + text;
        }
        if (lightingRuntimeReady) {
          lightingControlMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.LightingRestoreHint) { Enabled = false });
          ToolStripMenuItem lightingUnsetItem = new ToolStripMenuItem(Strings.LightingUnset) {
            Checked = lightingRuntime.IsLightingUnset,
            ToolTipText = Strings.LightingUnsetTip
          };
          lightingUnsetItem.Click += async (sender, args) => {
            await RunLightingCommandAsync(() => Task.FromResult(
              lightingRuntime.SetLightingUnset(!lightingRuntime.IsLightingUnset)));
          };
          lightingRuntime.LightingUnsetChanged += (sender, args) => {
            Action update = () => {
              bool unset = lightingRuntime.IsLightingUnset;
              lightingUnsetItem.Checked = unset;
              UpdateNormalSwitchChecks();
            };
            if (menu.IsDisposed) return;
            if (menu.InvokeRequired) menu.BeginInvoke(update);
            else update();
          };
          lightingControlMenu.DropDownItems.Add(lightingUnsetItem);
          lightingControlMenu.DropDownItems.Add(new ToolStripSeparator());
        }

        // ---------- 四分区/单分区键盘 ----------
        if (lightingRuntimeReady && lightingRuntime.KeyboardZoneCount > 0) {
          string zoneTitle = lightingRuntime.KeyboardZoneCount == 1 ? "单区背光" : Strings.LightingFourZoneKeyboard;
          ToolStripMenuItem kbMenu = new ToolStripMenuItem(zoneTitle);
          kbMenu.DropDownItems.Add(new ToolStripSeparator());
          AddLightingUI(kbMenu, LightingDevice.Keyboard, true);
          lightingControlMenu.DropDownItems.Add(kbMenu);
        } else if (lightingRuntimeReady && lightingRuntime.KeyboardKind == NotebookKeyboardKind.Normal) {
          normalOnItem = CreateMenuItem(Strings.LightingOn, "lightSwitch", async (s1, e1) => {
            bool success = await RunLightingCommandAsync(() => lightingRuntime.SetZoneBrightnessAsync(ZoneLightingTarget.Keyboard, 228));
            UpdateNormalSwitchChecks();
            if (success) {
              brightness = 228;
              if (brightnessItem != null) brightnessItem.Text = FormatHardwareBrightness(228);
            }
          }, NotebookLightingRuntime.ShouldCheckNormalBacklightOption(lightingRuntime.IsLightingUnset, brightness, 228));
          lightingControlMenu.DropDownItems.Add(normalOnItem);
          normalOffItem = CreateMenuItem(Strings.LightingOff, "lightSwitch", async (s1, e1) => {
            bool success = await RunLightingCommandAsync(() => lightingRuntime.SetZoneBrightnessAsync(ZoneLightingTarget.Keyboard, 100));
            UpdateNormalSwitchChecks();
            if (success) {
              brightness = 100;
              if (brightnessItem != null) brightnessItem.Text = FormatHardwareBrightness(100);
            }
          }, NotebookLightingRuntime.ShouldCheckNormalBacklightOption(lightingRuntime.IsLightingUnset, brightness, 100));
          lightingControlMenu.DropDownItems.Add(normalOffItem);
        }

        // ---------- 灯条 ----------
        if (supportLightbar) {
          ToolStripMenuItem lbMenu = new ToolStripMenuItem(Strings.LightingLightBar);
          lbMenu.DropDownItems.Add(new ToolStripSeparator());
          AddLightingUI(lbMenu, LightingDevice.LightBar, false);
          lightingControlMenu.DropDownItems.Add(lbMenu);
        }

        // ---------- 单键 RGB ----------
        if (kbType == NbKeyboardLightingType.RgbPerKey) {
          ToolStripMenuItem perKeyMenu = new ToolStripMenuItem(Strings.LightingPerKeyTitle);
          AddPerKeyLightingUI(perKeyMenu);
          lightingControlMenu.DropDownItems.Add(perKeyMenu);
        }

        // ---------- 状态显示 ----------
        lightingControlMenu.DropDownItems.Add(new ToolStripSeparator());

        brightnessItem = new ToolStripMenuItem(FormatHardwareBrightness(-1)) { Enabled = false };
        lightingControlMenu.DropDownItems.Add(brightnessItem);

        ToolStripMenuItem animationItem = null;
        if (supportAni) {
          animationItem = new ToolStripMenuItem($"{Strings.LightingHardwareStatus} · {Strings.LightingAnimationStatus}: {Strings.LightingStatusUnknown}") { Enabled = false };
          lightingControlMenu.DropDownItems.Add(animationItem);
        }

        ToolStripMenuItem zone1Item = null, zone2Item = null, zone3Item = null, zone4Item = null;
        ToolStripMenuItem singleZoneItem = null;
        string FormatHardwareZone(int zone, RgbColor? color) {
          string label = kbType == NbKeyboardLightingType.OneZoneWithNumpad || kbType == NbKeyboardLightingType.OneZoneWithoutNumpad
            ? Strings.LightingSingleZoneColor : Strings.LightingZoneTag + (zone + 1);
          string value = !color.HasValue ? Strings.LightingStatusUnknown : $"RGB({color.Value.R},{color.Value.G},{color.Value.B})";
          return $"{Strings.LightingHardwareStatus} · {label}: {value}";
        }

        if (kbType == NbKeyboardLightingType.FourZoneWithNumpad || kbType == NbKeyboardLightingType.FourZoneWithoutNumpad) {
          zone1Item = new ToolStripMenuItem(FormatHardwareZone(0, null)) { Enabled = false };
          zone2Item = new ToolStripMenuItem(FormatHardwareZone(1, null)) { Enabled = false };
          zone3Item = new ToolStripMenuItem(FormatHardwareZone(2, null)) { Enabled = false };
          zone4Item = new ToolStripMenuItem(FormatHardwareZone(3, null)) { Enabled = false };
          lightingControlMenu.DropDownItems.Add(zone1Item);
          lightingControlMenu.DropDownItems.Add(zone2Item);
          lightingControlMenu.DropDownItems.Add(zone3Item);
          lightingControlMenu.DropDownItems.Add(zone4Item);
        } else if (kbType == NbKeyboardLightingType.OneZoneWithNumpad || kbType == NbKeyboardLightingType.OneZoneWithoutNumpad) {
          singleZoneItem = new ToolStripMenuItem(FormatHardwareZone(0, null)) { Enabled = false };
          lightingControlMenu.DropDownItems.Add(singleZoneItem);
        }


        // 每次打开菜单时通过统一队列异步刷新状态，避免 WMI 阻塞 UI。
        bool lightingStatusRefreshRunning = false;
        lightingControlMenu.DropDownOpening += async (s, e) => {
          if (!lightingRuntimeReady || lightingStatusRefreshRunning) return;
          lightingStatusRefreshRunning = true;
          try {
            // 启动恢复（含语言布局初始化）必须先完成，避免硬件刷新与恢复写入交错。
            if (lightingStartupRestore != null) {
              try { await lightingStartupRestore; }
              catch (Exception) { /* 启动任务已记录异常；仍尝试读取实际状态。 */ }
            }
            ZoneLightingState state = await lightingRuntime.RefreshZoneKeyboardStateAsync();
            if (state == null) {
              if (kbType == NbKeyboardLightingType.Normal)
                brightnessItem.Text = FormatHardwareBrightness(-1);
              return;
            }
            int b = state.Brightness >= 0 ? Math.Min(255, state.Brightness) : -1;
            var c = state.ZoneColors != null && state.ZoneColors.Count == 4 ? state.ZoneColors.ToArray() : null;
            brightnessItem.Text = FormatHardwareBrightness(b);

            if (animationItem != null) {
              int anim = state.AnimationEffect;
              animationItem.Text = $"{Strings.LightingHardwareStatus} · {Strings.LightingAnimationStatus}: {(anim != -1 ? "ID " + anim : Strings.LightingAnimationNone)}";
            }

            if (c != null && c.Length == 4) {
              if (zone1Item != null) zone1Item.Text = FormatHardwareZone(0, c[0]);
              if (zone2Item != null) zone2Item.Text = FormatHardwareZone(1, c[1]);
              if (zone3Item != null) zone3Item.Text = FormatHardwareZone(2, c[2]);
              if (zone4Item != null) zone4Item.Text = FormatHardwareZone(3, c[3]);
              if (singleZoneItem != null) singleZoneItem.Text = FormatHardwareZone(0, c[0]);
            }
          } finally {
            lightingStatusRefreshRunning = false;
          }
        };

        menu.Items.Add(lightingControlMenu);
      }

      menu.Items.Add(new ToolStripSeparator()); // Separator between groups
      ToolStripMenuItem CreateMonitorMetricItem(string text, string group, Func<bool> getValue, Action<bool> setValue, string configName) {
        var item = new ToolStripMenuItem(text) {
          Tag = group,
          Checked = getValue()
        };
        item.Click += (s, e) => {
          bool value = !getValue();
          setValue(value);
          item.Checked = value;
          SaveConfig(configName);
          RefreshMonitorDisplay();
        };
        return item;
      }

      ToolStripMenuItem hardwareMonitorMenu = new ToolStripMenuItem(Strings.HwMonitor);
      ToolStripMenuItem monitorCPUMenu = new ToolStripMenuItem(Strings.MonitorCpuLabel);
      monitorCPUMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorCpuOn, "monitorCPUGroup", (s, e) => {
        bool wasAllOff = !monitorCPU && !monitorGPU;
        monitorCPU = true;
        cpuTempReady = false; // 等待获取到温度后再参与风扇控制
        rawPowerCPU = 0f;     // 清除可能残留的脏功率值
        rawFrequencyCPU = 0f;
        CPUPower = 0f;
        CPUFrequency = 0f;
        if (wasAllOff) {
          // 从全关状态重启监控进程
          tempReady = false;
          gpuTempReady = false;
          StartHardwareMonitor();
        } else {
          SetCpuMonitorState(true);
        }
        SaveConfig("MonitorCPU");
      }, true));
      monitorCPUMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorCpuOff, "monitorCPUGroup", (s, e) => {
        // 自动转速模式下禁止彻底关闭监控
        if (!monitorGPU && fanControl == "auto") {
          MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.MonitorAutoFanWarning, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Warning);
          UpdateCheckedState("monitorCPUGroup", monitorCPU ? Strings.MonitorCpuOn : Strings.MonitorCpuOff);
          skipCheckedUpdate = true;
          return;
        }
        monitorCPU = false;
        cpuTempReady = false;
        rawPowerCPU = 0f;  // 关闭时清零，避免重新开启时读到旧值
        rawFrequencyCPU = 0f;
        CPUPower = 0f;
        CPUFrequency = 0f;
        SetCpuMonitorState(false);
        // 若CPU和GPU均已关闭，停止监控进程
        if (!monitorCPU && !monitorGPU) {
          StopHardwareMonitor();
        }
        SaveConfig("MonitorCPU");
        // 手动更新勾选状态（因为提前 return 会跳过 CreateMenuItem 的自动勾选）
      }, false));
      monitorCPUMenu.DropDownItems.Add(new ToolStripSeparator());
      monitorCPUMenu.DropDownItems.Add(CreateMonitorMetricItem(Strings.MonitorCpuTempLabel, "showCPUTempGroup", () => showCPUTemp, value => showCPUTemp = value, "ShowCPUTemp"));
      monitorCPUMenu.DropDownItems.Add(CreateMonitorMetricItem(Strings.MonitorCpuPowerLabel, "showCPUPowerGroup", () => showCPUPower, value => showCPUPower = value, "ShowCPUPower"));
      monitorCPUMenu.DropDownItems.Add(CreateMonitorMetricItem(Strings.MonitorCpuFrequencyLabel, "showCPUFrequencyGroup", () => showCPUFrequency, value => showCPUFrequency = value, "ShowCPUFrequency"));
      hardwareMonitorMenu.DropDownItems.Add(monitorCPUMenu);
      if (hasNVIDIAGpu) {
        ToolStripMenuItem monitorGPUMenu = new ToolStripMenuItem(Strings.MonitorGpuLabel);
        monitorGPUMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorGpuOn, "monitorGPUGroup", (s, e) => {
          bool wasAllOff = !monitorCPU && !monitorGPU;
          monitorGPU = true;
          gpuTempReady = false; // 等待获取到温度后再参与风扇控制
          rawPowerGPU = 0f;     // 清除可能残留的脏功率值
          rawFrequencyGPU = 0f;
          GPUPower = 0f;
          GPUFrequency = 0f;
          if (hasStopAuto)
            autoStopMonitorGPU = false;
          //重置自动开启标志
          hasStartAuto = false;
          autoStartMonitorGPU = true;
          if (wasAllOff) {
            // 从全关状态重启监控进程
            tempReady = false;
            cpuTempReady = false;
            rawPowerCPU = 0f;
            rawFrequencyCPU = 0f;
            CPUPower = 0f;
            CPUFrequency = 0f;
            StartHardwareMonitor();
          } else {
            SetGpuMonitorState(true);
          }
          SaveConfig("MonitorGPU");
        }, true));
        monitorGPUMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorGpuOff, "monitorGPUGroup", (s, e) => {
          // 自动转速模式下禁止彻底关闭监控
          if (!monitorCPU && fanControl == "auto") {
            MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.MonitorAutoFanWarning, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            UpdateCheckedState("monitorGPUGroup", monitorGPU ? Strings.MonitorGpuOn : Strings.MonitorGpuOff);
            skipCheckedUpdate = true;
            return;
          }
          monitorGPU = false;
          gpuTempReady = false;
          rawPowerGPU = 0f;  // 关闭时清零，避免重新开启时读到旧值
          rawFrequencyGPU = 0f;
          GPUPower = 0f;
          GPUFrequency = 0f;
          if (hasStartAuto)
            autoStartMonitorGPU = false;
          //重置自动关闭标志
          hasStopAuto = false;
          autoStopMonitorGPU = true;
          SetGpuMonitorState(false);
          // 若CPU和GPU均已关闭，停止监控进程
          if (!monitorCPU && !monitorGPU) {
            StopHardwareMonitor();
          }
          SaveConfig("MonitorGPU");
        }, false));
        monitorGPUMenu.DropDownItems.Add(new ToolStripSeparator());
        monitorGPUMenu.DropDownItems.Add(CreateMonitorMetricItem(Strings.MonitorGpuTempLabel, "showGPUTempGroup", () => showGPUTemp, value => showGPUTemp = value, "ShowGPUTemp"));
        monitorGPUMenu.DropDownItems.Add(CreateMonitorMetricItem(Strings.MonitorGpuPowerLabel, "showGPUPowerGroup", () => showGPUPower, value => showGPUPower = value, "ShowGPUPower"));
        monitorGPUMenu.DropDownItems.Add(CreateMonitorMetricItem(Strings.MonitorGpuFrequencyLabel, "showGPUFrequencyGroup", () => showGPUFrequency, value => showGPUFrequency = value, "ShowGPUFrequency"));
        hardwareMonitorMenu.DropDownItems.Add(monitorGPUMenu);
      }
      ToolStripMenuItem monitorFanMenu = new ToolStripMenuItem(Strings.MonitorFanLabel);
      monitorFanMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorFanOn, "monitorFanGroup", (s, e) => {
        monitorFan = true;
        SaveConfig("MonitorFan");
      }, false));
      monitorFanMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorFanOff, "monitorFanGroup", (s, e) => {
        monitorFan = false;
        SaveConfig("MonitorFan");
      }, true));
      hardwareMonitorMenu.DropDownItems.Add(monitorFanMenu);
      ToolStripMenuItem monitorRefreshMenu = new ToolStripMenuItem(Strings.MonitorRefresh);
      monitorRefreshMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorRefreshHigh, "monitorRefreshGroup", (s, e) => {
        monitorRefreshRate = "high";
        tooltipUpdateTimer.Interval = 250;
        SetMonitorInterval(250);
        SaveConfig("MonitorRefreshRate");
      }, false));
      monitorRefreshMenu.DropDownItems.Add(CreateMenuItem(Strings.MonitorRefreshLow, "monitorRefreshGroup", (s, e) => {
        monitorRefreshRate = "low";
        tooltipUpdateTimer.Interval = 1000;
        SetMonitorInterval(1000);
        SaveConfig("MonitorRefreshRate");
      }, true));
      hardwareMonitorMenu.DropDownItems.Add(monitorRefreshMenu);
      ToolStripMenuItem tempDisplayMenu = new ToolStripMenuItem(Strings.TempDisplay);
      tempDisplayMenu.DropDownItems.Add(CreateMenuItem(Strings.TempSmoothed, "tempDisplayGroup", (s, e) => {
        tempDisplayMode = "smoothed";
        SaveConfig("TempDisplayMode");
      }, true));
      tempDisplayMenu.DropDownItems.Add(CreateMenuItem(Strings.TempRaw, "tempDisplayGroup", (s, e) => {
        tempDisplayMode = "raw";
        SaveConfig("TempDisplayMode");
      }, false));
      hardwareMonitorMenu.DropDownItems.Add(tempDisplayMenu);
      menu.Items.Add(hardwareMonitorMenu);
      ToolStripMenuItem floatingBarMenu = new ToolStripMenuItem(Strings.FloatingBar);
      floatingBarMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.FloatingToggleTip) { Enabled = false });
      floatingBarMenu.DropDownItems.Add(CreateMenuItem(Strings.FloatingHide, "floatingBarGroup", (s, e) => {
        floatingBar = "off";
        CloseFloatingForm();
        SaveConfig("FloatingBar");
      }, true));
      floatingBarMenu.DropDownItems.Add(CreateMenuItem(Strings.FloatingShow, "floatingBarGroup", (s, e) => {
        floatingBar = "on";
        ShowFloatingForm();
        SaveConfig("FloatingBar");
      }, false));
      floatingBarMenu.DropDownItems.Add(new ToolStripSeparator()); // Separator between groups
      floatingBarMenu.DropDownItems.Add(new ToolStripMenuItem(Strings.SetTextSizeSlider) { Enabled = false });
      textSizeTrackBar = new ToolStripTrackBar();
      textSizeTrackBar.Minimum = 6;
      textSizeTrackBar.Maximum = 18;
      textSizeTrackBar.Value = 10;
      textSizeTrackBar.TickFrequency = textSizeTrackBar.Maximum - textSizeTrackBar.Minimum;
      textSizeTrackBar.Width = 400;

      textSizeLabel = new ToolStripMenuItem(string.Format(Strings.CurrentSliderValueTemp, $"{textSizeTrackBar.Value * 4}")) { Enabled = false };

      textSizeTrackBar.ValueChanged += (sender, e) => {
        int calculatedSize = textSizeTrackBar.Value * 4; // 实际值 24 - 72
        textSizeLabel.Text = string.Format(Strings.CurrentSliderValueTemp, $"{textSizeTrackBar.Value * 4}");
        textSize = calculatedSize;

        // 即时刷新浮窗
        if (floatingForm != null && floatingForm.Visible) {
          floatingForm.SetText(monitorText(), textSize, floatingBarLoc, GetFloatingScreen());
        }
        SaveConfig("FloatingBarSize");
      };

      textSizeTrackBar.MouseUp += (sender, e) => {
        SaveConfig("FloatingBarSize");
      };

      floatingBarMenu.DropDownItems.Add(textSizeTrackBar);
      floatingBarMenu.DropDownItems.Add(textSizeLabel);
      floatingBarMenu.DropDownItems.Add(new ToolStripSeparator()); // Separator between groups
      floatingBarMenu.DropDownItems.Add(CreateMenuItem(Strings.FloatingLocLeft, "floatingBarLocGroup", (s, e) => {
        floatingBarLoc = "left";
        UpdateFloatingText();
        SaveConfig("FloatingBarLoc");
      }, true));
      floatingBarMenu.DropDownItems.Add(CreateMenuItem(Strings.FloatingLocRight, "floatingBarLocGroup", (s, e) => {
        floatingBarLoc = "right";
        UpdateFloatingText();
        SaveConfig("FloatingBarLoc");
      }, false));
      floatingBarMenu.DropDownItems.Add(new ToolStripSeparator());

      // ---- 显示器选择 ----
      ToolStripMenuItem floatingScreenMenu = new ToolStripMenuItem(Strings.FloatingScreen);
      // 每次打开时动态枚举当前所有显示器，并标记当前选中项
      floatingScreenMenu.DropDownOpening += (s, e) => {
        floatingScreenMenu.DropDownItems.Clear();
        var screens = Screen.AllScreens
            .OrderBy(sc => sc.Primary ? 0 : 1)
            .ThenBy(sc => sc.Bounds.Left)
            .ToArray();
        for (int idx = 0; idx < screens.Length; idx++) {
          var sc = screens[idx];
          int displayNum = idx + 1;
          string deviceName = sc.DeviceName;
          string label = $"{Strings.FloatingScreen} {displayNum}";
          if (sc.Primary) label += $"  ({Strings.FloatingScreenPrimary})";
          bool isCurrent = floatingBarScreen == deviceName
                        || (string.IsNullOrEmpty(floatingBarScreen) && sc.Primary);
          var screenItem = new ToolStripMenuItem(label) {
            Tag = "floatingScreenGroup",
            Checked = isCurrent
          };
          screenItem.Click += (sender, args) => {
            floatingBarScreen = deviceName;
            // 同步取消其他项的勾选
            foreach (ToolStripMenuItem mi in floatingScreenMenu.DropDownItems.OfType<ToolStripMenuItem>())
              mi.Checked = (mi == screenItem);
            // 移动浮窗到新显示器（若已显示则关闭重建以确保跨屏幕渲染正确）
            if (floatingBar == "on") {
              CloseFloatingForm();
              ShowFloatingForm();
            }
            SaveConfig("FloatingBarScreen");
          };
          floatingScreenMenu.DropDownItems.Add(screenItem);
        }
      };
      floatingBarMenu.DropDownItems.Add(floatingScreenMenu);
      menu.Items.Add(floatingBarMenu);
      ToolStripMenuItem omenKeyMenu = new ToolStripMenuItem(Strings.OmenKeyMenu);
      omenKeyMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeyDefault, "omenKeyGroup", (s, e) => {
        tooltipUpdateTimer.Enabled = false;
        ApplyOmenKeyAction(OmenKeyActions.Default);
      }, omenKey == OmenKeyActions.Default));
      omenKeyMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeyToggle, "omenKeyGroup", (s, e) => {
        ApplyOmenKeyAction(OmenKeyActions.Overlay);
      }, omenKey == OmenKeyActions.Overlay));

      bool keepOmenKeyPresetCandidatesMenuOpen = false;

      ToolStripMenuItem omenKeyPresetCandidatesMenu = CreateMenuItem(Strings.OmenKeySwitchPreset, "omenKeyGroup", (s, e) => {
        ApplyOmenKeyAction(OmenKeyActions.Preset);
      }, omenKey == OmenKeyActions.Preset);

      omenKeyPresetCandidatesMenu.DropDownItems.Add(new ToolStripMenuItem());
      ToolStripDropDownClosingEventHandler keepPresetCandidatesMenuOpen = (s, e) => {
        if (keepOmenKeyPresetCandidatesMenuOpen && e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) {
          e.Cancel = true;
        }
      };
      menu.Closing += keepPresetCandidatesMenuOpen;
      omenKeyMenu.DropDown.Closing += keepPresetCandidatesMenuOpen;
      omenKeyPresetCandidatesMenu.DropDown.Closing += keepPresetCandidatesMenuOpen;
      omenKeyPresetCandidatesMenu.DropDown.Closed += (s, e) => {
        keepOmenKeyPresetCandidatesMenuOpen = false;
      };
      omenKeyPresetCandidatesMenu.DropDown.MouseLeave += (s, e) => {
        var dropDown = omenKeyPresetCandidatesMenu.DropDown;
        if (!dropDown.ClientRectangle.Contains(dropDown.PointToClient(Control.MousePosition))) {
          dropDown.Close(ToolStripDropDownCloseReason.CloseCalled);
        }
      };
      omenKeyPresetCandidatesMenu.DropDownOpening += (s, e) => {
        omenKeyPresetCandidatesMenu.DropDownItems.Clear();

        omenKeyPresetCandidatesMenu.DropDownItems.Add(
            new ToolStripMenuItem(Strings.scrollHint) { Enabled = false });
        omenKeyPresetCandidatesMenu.DropDownItems.Add(new ToolStripSeparator());

        var selectedPresetKeys = GetOmenKeyPresetCandidateKeys();
        foreach (string presetKey in GetAvailablePresetKeys()) {
          string localPresetKey = presetKey;
          var presetItem = new ToolStripMenuItem(GetPresetDisplayName(localPresetKey)) {
            Checked = selectedPresetKeys.Contains(localPresetKey),
            CheckOnClick = false
          };
          presetItem.MouseDown += (sender, args) => {
            if (args.Button == MouseButtons.Left) {
              keepOmenKeyPresetCandidatesMenuOpen = true;
            }
          };
          presetItem.Click += (sender, args) => {
            keepOmenKeyPresetCandidatesMenuOpen = true;
            bool nextState = !presetItem.Checked;
            if (SetOmenKeyPresetCandidate(localPresetKey, nextState)) {
              presetItem.Checked = nextState;
              SaveConfig("OmenKeyPresetCandidates");
            } else {
              presetItem.Checked = true;
            }
            menu.BeginInvoke(new Action(() => keepOmenKeyPresetCandidatesMenuOpen = false));
          };
          omenKeyPresetCandidatesMenu.DropDownItems.Add(presetItem);
        }
      };
      omenKeyMenu.DropDownItems.Add(omenKeyPresetCandidatesMenu);

      ToolStripMenuItem omenKeyLaunchAppMenu = CreateMenuItem(Strings.OmenKeyLaunchApp, "omenKeyGroup", (s, e) => {
        if (!IsOmenKeyAppTargetAvailable())
          SelectOmenKeyApp();
        else
          ApplyOmenKeyAction(OmenKeyActions.App);
      }, omenKey == OmenKeyActions.App);

      var currentAppItem = new ToolStripMenuItem($"{Strings.OmenKeyCurrentApp}: {GetOmenKeyAppDisplayName()}") { Enabled = false };

      // Refresh display items every time the submenu opens.
      // This covers: (a) initial startup where BuildTrayMenu runs before RestoreConfig loads saved values,
      // and (b) any stale state after actions that don't trigger a full menu rebuild.
      omenKeyLaunchAppMenu.DropDownOpening += (s, e) => {
        currentAppItem.Text = $"{Strings.OmenKeyCurrentApp}: {GetOmenKeyAppDisplayName()}";
      };

      omenKeyLaunchAppMenu.DropDownItems.Add(currentAppItem);
      omenKeyLaunchAppMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeySelectDesktopApp, null, (s, e) => {
        // Modeless editor: bring the existing window to the front when it is already open.
        SelectOmenKeyApp();
      }, false));
      omenKeyLaunchAppMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeySelectUwpApp, null, (s, e) => {
        SelectOmenKeyUwpApp();
      }, false));
      omenKeyLaunchAppMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeyClearApp, null, (s, e) => {
        omenKeyAppPath = "";
        omenKeyAppName = "";
        SaveConfig("OmenKeyAppPath");
        SaveConfig("OmenKeyAppName");
        if (omenKey == OmenKeyActions.App) {
          ApplyOmenKeyAction(OmenKeyActions.None);
          UpdateCheckedState("omenKeyGroup", Strings.OmenKeyNone);
        }
        currentAppItem.Text = $"{Strings.OmenKeyCurrentApp}: {GetOmenKeyAppDisplayName()}";
      }, false));
      omenKeyMenu.DropDownItems.Add(omenKeyLaunchAppMenu);

      ToolStripMenuItem omenKeyShortcutMenu = CreateMenuItem(Strings.OmenKeyShortcut, "omenKeyGroup", (s, e) => {
        if (string.IsNullOrWhiteSpace(omenKeyShortcut))
          SelectOmenKeyShortcut();
        else
          ApplyOmenKeyAction(OmenKeyActions.Shortcut);
      }, omenKey == OmenKeyActions.Shortcut);

      var currentShortcutItem = new ToolStripMenuItem($"{Strings.OmenKeyCurrentShortcut}: {FormatOmenKeyShortcut(omenKeyShortcut)}") { Enabled = false };

      omenKeyShortcutMenu.DropDownOpening += (s, e) => {
        currentShortcutItem.Text = $"{Strings.OmenKeyCurrentShortcut}: {FormatOmenKeyShortcut(omenKeyShortcut)}";
      };

      omenKeyShortcutMenu.DropDownItems.Add(currentShortcutItem);
      omenKeyShortcutMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeySetShortcut, null, (s, e) => {
        SelectOmenKeyShortcut();
      }, false));
      omenKeyShortcutMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeyClearShortcut, null, (s, e) => {
        omenKeyShortcut = "";
        SaveConfig("OmenKeyShortcut");
        if (omenKey == OmenKeyActions.Shortcut) {
          ApplyOmenKeyAction(OmenKeyActions.None);
          UpdateCheckedState("omenKeyGroup", Strings.OmenKeyNone);
        }
        currentShortcutItem.Text = $"{Strings.OmenKeyCurrentShortcut}: {FormatOmenKeyShortcut(omenKeyShortcut)}";
      }, false));
      omenKeyMenu.DropDownItems.Add(omenKeyShortcutMenu);

      omenKeyMenu.DropDownItems.Add(new ToolStripSeparator());
      omenKeyMenu.DropDownItems.Add(CreateMenuItem(Strings.OmenKeyNone, "omenKeyGroup", (s, e) => {
        ApplyOmenKeyAction(OmenKeyActions.None);
      }, omenKey == OmenKeyActions.None));

      menu.Items.Add(omenKeyMenu);

      ToolStripMenuItem settingMenu = new ToolStripMenuItem(Strings.OtherSettings);
      settingMenu.DropDownItems.Add(new ToolStripMenuItem("OMEN Light Studio…", null,
        (s, e) => LightStudioControl.Open()));
      ToolStripMenuItem colorModeMenu = new ToolStripMenuItem(Strings.ColorModeMenu);
      var colorModes = new (string label, string code)[] {
        (Strings.ColorModeLight, AppTheme.LightMode),
        (Strings.ColorModeDark, AppTheme.DarkMode),
        (Strings.ColorModeSystem, AppTheme.SystemMode),
      };
      foreach (var mode in colorModes) {
        var localMode = mode;
        colorModeMenu.DropDownItems.Add(CreateMenuItem(localMode.label, "colorModeGroup", (s, e) => {
          colorMode = localMode.code;
          AppTheme.SetMode(colorMode);
          SaveConfig("ColorMode");
        }, colorMode == localMode.code));
      }
      settingMenu.DropDownItems.Add(colorModeMenu);
      languageMenu = new ToolStripMenuItem(Strings.LanguageMenu);
      var langItems = new (string label, string code)[] {
        (Strings.LangSimplified,  "zh-CN"),
        (Strings.LangTraditional, "zh-TW"),
        (Strings.LangEnglish,     "en"),
      };
      foreach (var lang in langItems) {
        var localLang = lang;
        var langItem = new ToolStripMenuItem(localLang.label) {
          Tag = "languageGroup",
          Checked = (appLanguage == localLang.code)
        };
        langItem.Click += (s, e) => {
          if (appLanguage == localLang.code) return;

          CloseAllOpenForms();
          appLanguage = localLang.code;
          ApplyLanguage(appLanguage);
          SaveConfig("AppLanguage");
          RefreshMenu();
        };
        languageMenu.DropDownItems.Add(langItem);
      }
      settingMenu.DropDownItems.Add(languageMenu);
      ToolStripMenuItem customIconMenu = new ToolStripMenuItem(Strings.IconMenu);
      customIconMenu.DropDownItems.Add(CreateMenuItem(Strings.IconOriginal, "customIconGroup", (s, e) => {
        customIcon = "original";
        trayIcon.Icon = Properties.Resources.smallfan;
        SaveConfig("CustomIcon");
      }, true));
      customIconMenu.DropDownItems.Add(CreateMenuItem(Strings.IconCustom, "customIconGroup", (s, e) => {
        customIcon = "custom";
        SetCustomIcon();
        SaveConfig("CustomIcon");
      }, false));
      customIconMenu.DropDownItems.Add(CreateMenuItem(Strings.IconDynamic, "customIconGroup", (s, e) => {
        customIcon = "dynamic";
        UpdateDynamicIcon();
        SaveConfig("CustomIcon");
      }, false));
      settingMenu.DropDownItems.Add(customIconMenu);
      ToolStripMenuItem dataLocalizeMenu = new ToolStripMenuItem(Strings.DataLocalize);
      dataLocalizeMenu.DropDownItems.Add(CreateMenuItem(Strings.Enable, "dataLocalizeGroup", (s, e) => {
        dataLocalize = "on";
        SaveConfig("DataLocalize");
      }, false));
      dataLocalizeMenu.DropDownItems.Add(CreateMenuItem(Strings.Disable, "dataLocalizeGroup", (s, e) => {
        dataLocalize = "off";
        SaveConfig("DataLocalize");
      }, true));
      settingMenu.DropDownItems.Add(dataLocalizeMenu);
      ToolStripMenuItem autoStartMenu = new ToolStripMenuItem(Strings.AutoStart);
      autoStartMenu.DropDownItems.Add(CreateMenuItem(Strings.Enable, "autoStartGroup", (s, e) => {
        autoStart = "on";
        System.Threading.Tasks.Task.Run(() => AutoStartEnable());
        SaveConfig("AutoStart");
      }, false));
      autoStartMenu.DropDownItems.Add(CreateMenuItem(Strings.Disable, "autoStartGroup", (s, e) => {
        autoStart = "off";
        System.Threading.Tasks.Task.Run(() => AutoStartDisable());
        SaveConfig("AutoStart");
      }, true));
      settingMenu.DropDownItems.Add(autoStartMenu);

      menu.Items.Add(settingMenu);

      menu.Items.Add(new ToolStripSeparator()); // Separator between groups
      menu.Items.Add(CreateMenuItem(Strings.Help, null, (s, e) => {
        HelpForm.Instance.Show();
      }, false));
      menu.Items.Add(new ToolStripSeparator()); // Separator between groups
      menu.Items.Add(CreateMenuItem(Strings.Exit, null, (s, e) => Exit(), false));

      // 所有菜单项添加完毕后，递归挂载 Closing 事件并应用当前颜色模式
      AttachClosingHandler(menu);
      AppTheme.Apply(menu);
    }

    static void AttachClosingHandler(ToolStripDropDown dropDown) {
      dropDown.Closing -= TrayMenu_Closing;
      dropDown.Closing += TrayMenu_Closing;

      foreach (ToolStripItem item in dropDown.Items) {
        if (item is ToolStripMenuItem menuItem && menuItem.HasDropDownItems) {
          AttachClosingHandler(menuItem.DropDown);
        }
      }
    }

    static void TrayMenu_Closing(object sender, ToolStripDropDownClosingEventArgs e) {
      if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) {
        e.Cancel = true;  // 只拦截点击菜单项导致的关闭
      }
      // 其余原因（失焦、ESC、AppClicked 等）全部放行，不设 e.Cancel
    }

    static ToolStripMenuItem FindMenuItemByName(ToolStripItemCollection items, string name) {
      foreach (ToolStripMenuItem item in items.OfType<ToolStripMenuItem>()) {
        if (item.Name == name) return item;
        if (item.HasDropDownItems) {
          var found = FindMenuItemByName(item.DropDownItems, name);
          if (found != null) return found;
        }
      }
      return null;
    }

    // 停止除尘时同步恢复正转，再恢复原来的风扇控制模式；不依赖自动调速 timer 或延迟 watchdog。
    static void StopCleanCreekAndRestore(ToolStripMenuItem fanControlMenu, bool legacy) {
      try {
        SetMaxFanSpeedOff();

        bool restored;
        if (legacy) {
          restored = ClearLegacyCleanCreekWithRetry();
        } else {
          int forwardSpeed = GetCleanCreekRestoreSpeed();
          Logger.Info($"CleanCreek stop: mode={fanControl}, forward level={forwardSpeed}, path=new");
          restored = SetFanLevelWithRetry(forwardSpeed, forwardSpeed, Is3FanNb);
        }

        if (!restored) {
          Logger.Error($"CleanCreek stop: failed to restore forward rotation, path={(legacy ? "legacy" : "new")}");
        }
      } catch (Exception ex) {
        Logger.Error($"CleanCreek stop: {ex.Message}");
      } finally {
        fanControlMenu.Enabled = true;
        RestoreFanControl();
      }
    }

    static bool SetFanLevelWithRetry(int fanSpeed1, int fanSpeed2, bool fan3) {
      for (int i = 0; i < 3; i++) {
        if (SetFanLevel(fanSpeed1, fanSpeed2, fan3))
          return true;
        if (i < 2)
          Thread.Sleep(100);
      }
      return false;
    }

    // 优先沿用当前模式的有效档位；取不到时使用固定正转档位，避免自动模式无温度时保持反转。
    static int GetCleanCreekRestoreSpeed() {
      if (fanControl != null && fanControl.Contains(" RPM")) {
        int rpm;
        if (int.TryParse(fanControl.Replace(" RPM", "").Trim(), out rpm) && rpm > 0)
          return Math.Max(1, rpm / 100);
      }

      if (fanControl == "auto") {
        int autoSpeed = GetFanSpeedForTemperature() / 100;
        if (autoSpeed > 0)
          return autoSpeed;
      }

      if (fanControl != null && fanControl.Contains("max") && platformMaxFanSpeed.HasValue && platformMaxFanSpeed.Value > 0)
        return platformMaxFanSpeed.Value / 100;

      return 50;
    }

    // Legacy 停止后确认 bit7 已清除；bit1 由 SetLegacyCleanCreek 按 Trigger 协议设置。
    static bool ClearLegacyCleanCreekWithRetry() {
      for (int i = 0; i < 3; i++) {
        if (i > 0)
          Thread.Sleep(200);
        if (!SetLegacyCleanCreek(false))
          continue;

        byte[] state = SendOmenBiosWmi(44, null, 4, 1);
        if (state != null && state.Length >= 4 && (state[3] & 0x80) == 0)
          return true;
      }
      return false;
    }

    public static void StartCleanCreekWithProgress(int durationMs, string title, Action startCleanAction, Action stopCleanAction) {
      // 创建进度窗体
      Form progressForm = new Form();
      progressForm.Text = title;
      progressForm.Size = new System.Drawing.Size(300, 150);
      progressForm.FormBorderStyle = FormBorderStyle.FixedDialog;
      progressForm.ControlBox = false;
      progressForm.StartPosition = FormStartPosition.CenterScreen;

      Label lblMessage = new Label();
      lblMessage.Text = string.Format(Strings.CleanCreekProgressMessageTemplate, durationMs / 1000);
      lblMessage.Dock = DockStyle.Top;
      lblMessage.Height = 40;
      lblMessage.TextAlign = ContentAlignment.MiddleCenter;

      Button btnStop = new Button();
      btnStop.Text = Strings.CleanCreekStopButton;
      btnStop.DialogResult = DialogResult.Cancel;
      btnStop.Dock = DockStyle.Bottom;
      btnStop.Height = 35;

      progressForm.Controls.Add(lblMessage);
      progressForm.Controls.Add(btnStop);

      // 倒计时计时器
      System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
      timer.Interval = 1000; // 每秒更新一次
      DateTime startTime = DateTime.Now;
      int remainingSeconds = durationMs / 1000;
      timer.Tick += (sender, e) => {
        TimeSpan elapsed = DateTime.Now - startTime;
        int remaining = (int)(durationMs - elapsed.TotalMilliseconds) / 1000;
        if (remaining <= 0) {
          timer.Stop();
          progressForm.Close();      // 倒计时结束，关闭窗体
        } else {
          lblMessage.Text = string.Format(Strings.CleanCreekProgressMessageTemplate, remaining);
        }
      };

      // 停止按钮点击事件
      btnStop.Click += (sender, e) => {
        timer.Stop();
        progressForm.Close();          // 用户点击停止，关闭窗体
      };

      // 窗体关闭时执行停止清洁（无论是倒计时结束还是用户点击停止）
      progressForm.FormClosed += (sender, e) => {
        stopCleanAction?.Invoke();
      };

      // 开始清洁
      startCleanAction?.Invoke();

      // 启动倒计时
      timer.Start();

      // 显示模态对话框（阻止父窗体操作）
      AppTheme.Apply(progressForm);
      progressForm.ShowDialog();

      // 注意：ShowDialog 会阻塞直到窗体关闭，但内部倒计时和停止按钮正常工作
    }

    public class CustomTrackBar : TrackBar {
      private const int WM_MOUSEWHEEL = 0x020A;

      protected override void WndProc(ref Message m) {
        if (m.Msg == WM_MOUSEWHEEL) {
          // 解析滚轮滚动量
          int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
          Console.WriteLine($"delta: {delta}");
          if (delta < 120 || delta > 120) {
            delta = delta > 0 ? 120 : -120;
          }
          int newValue = this.Value + delta / 120;
          if (newValue < this.Minimum) newValue = this.Minimum;
          if (newValue > this.Maximum) newValue = this.Maximum;
          if (newValue != this.Value)
            this.Value = newValue;        // 触发 ValueChanged 事件

          // 标记消息已处理，不再调用默认窗口过程
          m.Result = IntPtr.Zero;
          return;
        }
        base.WndProc(ref m);
      }
    }

    public class ToolStripTrackBar : ToolStripControlHost {
      public ToolStripTrackBar() : base(new CustomTrackBar()) {
        // 确保宿主允许自定义宽度，内部控件填充
        this.AutoSize = false;
        this.Width = 800;          // 默认宽度
        TrackBarControl.Dock = DockStyle.Fill;
      }

      // 公开内部 TrackBar 控件
      public TrackBar TrackBarControl => Control as TrackBar;

      // 常用属性代理
      public int Minimum {
        get => TrackBarControl.Minimum;
        set => TrackBarControl.Minimum = value;
      }

      public int Maximum {
        get => TrackBarControl.Maximum;
        set => TrackBarControl.Maximum = value;
      }

      public int Value {
        get => TrackBarControl.Value;

        set {
          int v = value;
          if (v < TrackBarControl.Minimum) v = TrackBarControl.Minimum;
          if (v > TrackBarControl.Maximum) v = TrackBarControl.Maximum;
          if (v != value) Debug.WriteLine($"[TrackBar] clamp {value}->{v} ({TrackBarControl.Minimum}..{TrackBarControl.Maximum})");
          TrackBarControl.Value = v;
        }
      }

      public int TickFrequency {
        get => TrackBarControl.TickFrequency;
        set => TrackBarControl.TickFrequency = value;
      }

      public Orientation Orientation {
        get => TrackBarControl.Orientation;
        set => TrackBarControl.Orientation = value;
      }

      // 直接设置内部控件宽度（如果需要独立控制）
      public int TrackBarWidth {
        get => TrackBarControl.Width;
        set => TrackBarControl.Width = value;
      }

      // 事件代理
      public event EventHandler ValueChanged {
        add => TrackBarControl.ValueChanged += value;
        remove => TrackBarControl.ValueChanged -= value;
      }

      // 注意：使用 new 隐藏基类 MouseUp，并使用 MouseEventHandler
      public new event MouseEventHandler MouseUp {
        add => TrackBarControl.MouseUp += value;
        remove => TrackBarControl.MouseUp -= value;
      }

      public new event MouseEventHandler MouseDown {
        add => TrackBarControl.MouseDown += value;
        remove => TrackBarControl.MouseDown -= value;
      }
    }

    static void AddLightingUI(ToolStripMenuItem parentMenu, LightingDevice device, bool isKeyboard) {
      NotebookLightingRuntime runtime = NotebookLightingRuntime.Current;
      ZoneLightingTarget target = isKeyboard ? ZoneLightingTarget.Keyboard : ZoneLightingTarget.LightBar;
      if (!runtime.IsSupported) {
        parentMenu.DropDownItems.Add(new ToolStripMenuItem(runtime.UnavailableReason) { Enabled = false });
        return;
      }

      ToolStripMenuItem brightnessMenu = new ToolStripMenuItem(Strings.LightingBrightness);
      int currentBrightness = runtime.GetZoneBrightness(target);
      int[] brightnessValues = { 0, 25, 50, 75, 100 };
      foreach (int value in brightnessValues) {
        var brightnessItem = new ToolStripMenuItem(value + "%") { Checked = value == currentBrightness };
        brightnessItem.Click += async (sender, args) => {
          bool success = await RunLightingCommandAsync(() => runtime.SetZoneBrightnessAsync(target, value));
          if (!success) return;
          foreach (ToolStripMenuItem mi in brightnessMenu.DropDownItems.OfType<ToolStripMenuItem>())
            mi.Checked = mi == brightnessItem;
        };
        brightnessMenu.DropDownItems.Add(brightnessItem);
      }
      parentMenu.DropDownItems.Add(brightnessMenu);

      ToolStripMenuItem staticColorMenu = new ToolStripMenuItem(Strings.LightingStaticColor);
      var staticColors = new (string name, byte r, byte g, byte b)[] {
        (Strings.LightingColorRed, 255, 0, 0), (Strings.LightingColorGreen, 0, 255, 0), (Strings.LightingColorBlue, 0, 0, 255),
        (Strings.LightingColorWhite, 255, 255, 255), (Strings.LightingColorCyan, 0, 255, 255),
        (Strings.LightingColorMagenta, 255, 0, 255), (Strings.LightingColorYellow, 255, 255, 0)
      };

      ToolStripMenuItem allZonesMenu = new ToolStripMenuItem(Strings.LightingAllZones);
      foreach (var color in staticColors) {
        var localColor = color;
        var colorItem = new ToolStripMenuItem(localColor.name) { Tag = new RgbColor(localColor.r, localColor.g, localColor.b) };
        colorItem.Click += async (sender, args) => {
          var rgb = new RgbColor(localColor.r, localColor.g, localColor.b);
          bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneStaticAsync(target, new[] { rgb, rgb, rgb, rgb }));
          if (!success) return;
          foreach (ToolStripMenuItem mi in allZonesMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == colorItem;
        };
        allZonesMenu.DropDownItems.Add(colorItem);
      }
      ToolStripMenuItem customGlobalColor = new ToolStripMenuItem(Strings.LightingCustom) { Tag = "custom" };
      customGlobalColor.Click += async (sender, args) => {
        using (ColorDialog cd = new ColorDialog { FullOpen = true }) {
          if (cd.ShowDialog() != DialogResult.OK) return;
          var rgb = new RgbColor(cd.Color.R, cd.Color.G, cd.Color.B);
          bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneStaticAsync(target, new[] { rgb, rgb, rgb, rgb }));
          if (!success) return;
          foreach (ToolStripMenuItem mi in allZonesMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = false;
        }
      };
      allZonesMenu.DropDownItems.Add(new ToolStripSeparator());
      allZonesMenu.DropDownItems.Add(customGlobalColor);
      staticColorMenu.DropDownItems.Add(allZonesMenu);

      int displayedZoneCount = isKeyboard ? runtime.KeyboardZoneCount : 4;
      for (int i = 0; i < displayedZoneCount; i++) {
        int zoneIndex = i;
        ToolStripMenuItem zoneMenu = new ToolStripMenuItem($"{Strings.LightingZone} {zoneIndex + 1}");
        foreach (var color in staticColors) {
          var localColor = color;
          var zoneColorItem = new ToolStripMenuItem(localColor.name) { Tag = new RgbColor(localColor.r, localColor.g, localColor.b) };
          zoneColorItem.Click += async (sender, args) => {
            List<RgbColor> currentColors = runtime.GetZoneColors(target);
            currentColors[zoneIndex] = new RgbColor(localColor.r, localColor.g, localColor.b);
            bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneStaticAsync(target, currentColors));
            if (!success) return;
            foreach (ToolStripMenuItem mi in zoneMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == zoneColorItem;
          };
          zoneMenu.DropDownItems.Add(zoneColorItem);
        }
        ToolStripMenuItem customZoneColor = new ToolStripMenuItem(Strings.LightingCustom) { Tag = "custom" };
        customZoneColor.Click += async (sender, args) => {
          using (ColorDialog cd = new ColorDialog { FullOpen = true }) {
            if (cd.ShowDialog() != DialogResult.OK) return;
            List<RgbColor> currentColors = runtime.GetZoneColors(target);
            currentColors[zoneIndex] = new RgbColor(cd.Color.R, cd.Color.G, cd.Color.B);
            bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneStaticAsync(target, currentColors));
            if (!success) return;
            foreach (ToolStripMenuItem mi in zoneMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = false;
          }
        };
        zoneMenu.DropDownItems.Add(new ToolStripSeparator());
        zoneMenu.DropDownItems.Add(customZoneColor);
        staticColorMenu.DropDownItems.Add(zoneMenu);
      }
      staticColorMenu.DropDownOpening += (sender, args) => UpdateZoneColorCheckedStates(staticColorMenu, runtime, target);
      UpdateZoneColorCheckedStates(staticColorMenu, runtime, target);
      parentMenu.DropDownItems.Add(staticColorMenu);

      if (supportAni) {
        ToolStripMenuItem animMenu = new ToolStripMenuItem(Strings.LightingAnimation);
        ZoneLightingProtocol zoneProtocol = runtime.GetZoneProtocol(target);
        bool isDojo = zoneProtocol == ZoneLightingProtocol.Dojo || zoneProtocol == ZoneLightingProtocol.DojoMcu;
        bool isDojoMcu = zoneProtocol == ZoneLightingProtocol.DojoMcu;
        ToolStripMenuItem effectMenu = new ToolStripMenuItem(Strings.LightingEffect);
        var anims = isDojoMcu
          ? new (string name, byte id)[] {
              (Strings.LightingAnimColorCycle, 4), (Strings.LightingAnimStarlight, 7), (Strings.LightingAnimBreathing, 2),
              (Strings.LightingAnimWave, 10), (Strings.LightingAnimRaindrop, 12), (Strings.LightingAnimAudioPulse, 14),
              (Strings.LightingAnimConfetti, 15), (Strings.LightingAnimSun, 16), (Strings.LightingAnimSwipe, 17)
            }
          : isDojo
            ? new (string name, byte id)[] {
                (Strings.LightingAnimColorCycle, 2), (Strings.LightingAnimStarlight, 3), (Strings.LightingAnimBreathing, 4), (Strings.LightingAnimWave, 6),
                (Strings.LightingAnimRaindrop, 7), (Strings.LightingAnimAudioPulse, 8), (Strings.LightingAnimConfetti, 9), (Strings.LightingAnimSun, 10), (Strings.LightingAnimSwipe, 11)
              }
            : new (string name, byte id)[] { (Strings.LightingAnimColorCycle, 2), (Strings.LightingAnimBreathing, 4) };
        foreach (var anim in anims) {
          var localAnim = anim;
          var animItem = new ToolStripMenuItem(localAnim.name) { Checked = runtime.GetZoneAnimation(target).Effect == localAnim.id };
          animItem.Click += async (sender, args) => {
            LightingEffectProfile effect = runtime.GetZoneAnimation(target);
            effect.Effect = localAnim.id;
            bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneAnimationAsync(target, effect));
            if (!success) return;
            foreach (ToolStripMenuItem mi in effectMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == animItem;
          };
          effectMenu.DropDownItems.Add(animItem);
        }
        animMenu.DropDownItems.Add(effectMenu);

        ToolStripMenuItem speedMenu = new ToolStripMenuItem(Strings.LightingSpeed);
        var speeds = new (string name, byte val)[] { (Strings.LightingSpeedSlow, 0), (Strings.LightingSpeedMedium, 1), (Strings.LightingSpeedFast, 2) };
        foreach (var sp in speeds) {
          var localSp = sp;
          var speedItem = new ToolStripMenuItem(localSp.name) { Checked = runtime.GetZoneAnimation(target).Speed == localSp.val };
          speedItem.Click += async (sender, args) => {
            LightingEffectProfile effect = runtime.GetZoneAnimation(target);
            effect.Speed = localSp.val;
            bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneAnimationAsync(target, effect));
            if (!success) return;
            foreach (ToolStripMenuItem mi in speedMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == speedItem;
          };
          speedMenu.DropDownItems.Add(speedItem);
        }
        animMenu.DropDownItems.Add(speedMenu);

        if (isDojo) {
          ToolStripMenuItem dirMenu = new ToolStripMenuItem(Strings.LightingDirection);
          var dirs = new (string name, byte val)[] { (Strings.LightingDirLeft, 0), (Strings.LightingDirRight, 1) };
          foreach (var d in dirs) {
            var localD = d;
            var dirItem = new ToolStripMenuItem(localD.name) { Checked = runtime.GetZoneAnimation(target).Direction == localD.val };
            dirItem.Click += async (sender, args) => {
              LightingEffectProfile effect = runtime.GetZoneAnimation(target);
              effect.Direction = localD.val;
              bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneAnimationAsync(target, effect));
              if (!success) return;
              foreach (ToolStripMenuItem mi in dirMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == dirItem;
            };
            dirMenu.DropDownItems.Add(dirItem);
          }
          animMenu.DropDownItems.Add(dirMenu);

          ToolStripMenuItem themeMenu = new ToolStripMenuItem(Strings.LightingTheme);
          var themes = new (string name, byte val)[] {
            (Strings.LightingThemeGalaxy, 0), (Strings.LightingThemeVolcano, 1), (Strings.LightingThemeJungle, 2),
            (Strings.LightingThemeOcean, 3), (Strings.LightingThemeCustom, 4)
          };
          foreach (var theme in themes) {
            var localTheme = theme;
            var themeItem = new ToolStripMenuItem(localTheme.name) { Checked = runtime.GetZoneAnimation(target).Themes == localTheme.val };
            themeItem.Click += async (sender, args) => {
              LightingEffectProfile effect = runtime.GetZoneAnimation(target);
              effect.Themes = localTheme.val;
              effect.Scheme = localTheme.val;
              bool success = await RunLightingCommandAsync(() => runtime.ApplyZoneAnimationAsync(target, effect));
              if (!success) return;
              foreach (ToolStripMenuItem mi in themeMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == themeItem;
            };
            themeMenu.DropDownItems.Add(themeItem);
          }
          animMenu.DropDownItems.Add(themeMenu);
        }
        parentMenu.DropDownItems.Add(animMenu);
      }
    }

    private static void UpdateZoneColorCheckedStates(ToolStripMenuItem staticColorMenu,
      NotebookLightingRuntime runtime, ZoneLightingTarget target) {
      List<RgbColor> colors = runtime.GetZoneColors(target);
      UpdateZoneColorItems((ToolStripMenuItem)staticColorMenu.DropDownItems[0], colors, -1);
      for (int zoneIndex = 0; zoneIndex < colors.Count && zoneIndex + 1 < staticColorMenu.DropDownItems.Count; zoneIndex++)
        UpdateZoneColorItems((ToolStripMenuItem)staticColorMenu.DropDownItems[zoneIndex + 1], colors, zoneIndex);
    }

    private static void UpdateZoneColorItems(ToolStripMenuItem menu, List<RgbColor> colors, int zoneIndex) {
      bool global = zoneIndex < 0;
      bool uniform = global && colors.Count > 0 && colors.All(color => color.Equals(colors[0]));
      bool presetMatched = false;
      foreach (ToolStripMenuItem item in menu.DropDownItems.OfType<ToolStripMenuItem>()) {
        if (!(item.Tag is RgbColor)) continue;
        RgbColor preset = (RgbColor)item.Tag;
        item.Checked = global
          ? uniform && colors.All(color => color.Equals(preset))
          : colors[zoneIndex].Equals(preset);
        presetMatched |= item.Checked;
      }
      foreach (ToolStripMenuItem item in menu.DropDownItems.OfType<ToolStripMenuItem>())
        if (string.Equals(item.Tag as string, "custom", StringComparison.Ordinal))
          item.Checked = global ? uniform && !presetMatched : !presetMatched;
    }

    private static PerKeyLightingEditorForm activePerKeyLightingEditor;

    static void AddPerKeyLightingUI(ToolStripMenuItem parentMenu) {
      NotebookLightingRuntime runtime = NotebookLightingRuntime.Current;
      if (!runtime.Initialize(deviceType.ToString(), systemSSID, cycleNumber.ToString(), true, supportLightbar, true, (int)kbType)) {
        parentMenu.DropDownItems.Add(new ToolStripMenuItem(runtime.UnavailableReason) { Enabled = false });
        return;
      }
      if (!runtime.IsPerKeySupported) {
        if (runtime.Device != null && runtime.Device.IsPerKey) {
          var initializeItem = new ToolStripMenuItem("初始化 / 重试通用逐键适配");
          initializeItem.Click += async (sender, args) => {
            LightingResult initialized = await runtime.InitializeDynamicPerKeyAsync(true);
            if (!initialized.Success) {
              Logger.Info("[WARN] " + initialized.Message);
              initializeItem.Text = initialized.Message;
              return;
            }
            parentMenu.DropDownItems.Clear();
            AddPerKeyLightingUI(parentMenu);
          };
          parentMenu.DropDownItems.Add(initializeItem);
        } else {
          parentMenu.DropDownItems.Add(new ToolStripMenuItem(runtime.PerKeyUnavailableReason) { Enabled = false });
        }
        return;
      }

      parentMenu.DropDownItems.Add(new ToolStripMenuItem(
        $"{runtime.Device.DeviceType} · {runtime.Layout.PacketLength} 槽位 · 配置 V{runtime.Profile.SchemaVersion}") { Enabled = false });
      var editorItem = new ToolStripMenuItem("Light Studio Lite（逐键编辑）");
      editorItem.Click += (sender, args) => {
        if (activePerKeyLightingEditor == null || activePerKeyLightingEditor.IsDisposed) {
          activePerKeyLightingEditor = new PerKeyLightingEditorForm(runtime);
          activePerKeyLightingEditor.FormClosed += (s, e) => activePerKeyLightingEditor = null;
          activePerKeyLightingEditor.Show();
        } else {
          activePerKeyLightingEditor.WindowState = FormWindowState.Normal;
          activePerKeyLightingEditor.BringToFront();
          activePerKeyLightingEditor.Activate();
        }
      };
      parentMenu.DropDownItems.Add(editorItem);
      parentMenu.DropDownItems.Add(new ToolStripSeparator());

      ToolStripMenuItem animMenu = null;
      var staticColorMenu = new ToolStripMenuItem(Strings.LightingPerKeyStaticColor);
      var colorPresets = new (string name, byte r, byte g, byte b)[] {
        (Strings.LightingColorRed, 255, 0, 0), (Strings.LightingColorGreen, 0, 255, 0),
        (Strings.LightingColorBlue, 0, 0, 255), (Strings.LightingColorWhite, 255, 255, 255),
        (Strings.LightingColorCyan, 0, 255, 255), (Strings.LightingColorMagenta, 255, 0, 255),
        (Strings.LightingColorYellow, 255, 255, 0)
      };
      foreach (var cp in colorPresets) {
        var localCp = cp;
        var presetColor = new RgbColor(localCp.r, localCp.g, localCp.b);
        var item = new ToolStripMenuItem(localCp.name) {
          Checked = runtime.Profile.Keyboard.Mode == LightingMode.Static &&
            runtime.Profile.Keyboard.StaticColors.Count > 0 &&
            runtime.Profile.Keyboard.StaticColors.Values.All(color => color.Equals(presetColor))
        };
        item.Click += async (sender, args) => {
          bool success = await RunLightingCommandAsync(() => runtime.ApplyStaticPresetAsync(new RgbColor(localCp.r, localCp.g, localCp.b)));
          if (success) {
            foreach (ToolStripMenuItem mi in staticColorMenu.DropDownItems.OfType<ToolStripMenuItem>())
              mi.Checked = mi == item;
            if (animMenu != null)
              foreach (ToolStripMenuItem mi in animMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = false;
          }
        };
        staticColorMenu.DropDownItems.Add(item);
      }
      parentMenu.DropDownItems.Add(staticColorMenu);

      animMenu = new ToolStripMenuItem(Strings.LightingPerKeyAnimation);
      var anims = new (string name, int effect)[] {
        (Strings.LightingAnimBreathing, McuLightingEffects.Breathing),
        ("闪烁", McuLightingEffects.Blinking),
        (Strings.LightingAnimColorCycle, McuLightingEffects.ColorCycle),
        ("静态随机", McuLightingEffects.StaticShuffle),
        (Strings.LightingAnimStarlight, McuLightingEffects.Starlight),
        ("残影", McuLightingEffects.Ghosting),
        ("涟漪", McuLightingEffects.Ripple),
        (Strings.LightingAnimWave, McuLightingEffects.Wave),
        ("流光", McuLightingEffects.LineStreak),
        (Strings.LightingAnimRaindrop, McuLightingEffects.Raindrop),
        ("OMEN X", McuLightingEffects.OmenX),
        ("五彩纸屑", McuLightingEffects.Confetti),
        (Strings.LightingAnimSun, McuLightingEffects.Sun),
        (Strings.LightingAnimSwipe, McuLightingEffects.Swipe)
      };
      IReadOnlyList<int> supportedAnimations = McuLightingEffects.GetPerKeyAnimationEffects(runtime.Device.DeviceType);
      var animationsByEffect = anims.ToDictionary(animation => animation.effect);
      foreach (int supportedEffect in supportedAnimations) {
        var local = animationsByEffect[supportedEffect];
        var item = new ToolStripMenuItem(local.name) {
          Checked = runtime.Profile.Keyboard.Mode == LightingMode.Animation && runtime.Profile.Keyboard.Animation.Effect == local.effect
        };
        item.Click += async (sender, args) => {
          bool success = await RunLightingCommandAsync(() => ApplyModifiedAnimationAsync(runtime, effect => {
            effect.Effect = local.effect;
            effect.Scheme = 0;
            // 官方 Starmade/Modena 在用户应用普通动画后写入 Flash；实时音频不走此入口。
            effect.SaveToFlash = McuLightingEffects.UsesOfficialDraxProtocol(runtime.Device.DeviceType);
          }));
          if (success) {
            foreach (ToolStripMenuItem mi in animMenu.DropDownItems.OfType<ToolStripMenuItem>())
              mi.Checked = mi == item;
            foreach (ToolStripMenuItem mi in staticColorMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = false;
          }
        };
        animMenu.DropDownItems.Add(item);
      }
      parentMenu.DropDownItems.Add(animMenu);

      var speedMenu = new ToolStripMenuItem(Strings.LightingSpeed);
      var speeds = new (string name, int value)[] {
        (Strings.LightingSpeedSlow, 0), (Strings.LightingSpeedMedium, 1), (Strings.LightingSpeedFast, 2)
      };
      foreach (var speed in speeds) {
        int value = speed.value;
        var item = new ToolStripMenuItem(speed.name) { Checked = runtime.Profile.Keyboard.Animation.Speed == value };
        item.Click += async (sender, args) => {
          bool success = await RunLightingCommandAsync(() => ApplyModifiedAnimationAsync(runtime, effect => effect.Speed = value));
          if (success)
            foreach (ToolStripMenuItem mi in speedMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == item;
        };
        speedMenu.DropDownItems.Add(item);
      }
      parentMenu.DropDownItems.Add(speedMenu);

      var directionMenu = new ToolStripMenuItem(Strings.LightingDirection);
      var directions = new (string name, int value)[] {
        ("向内", 0), ("向外", 1), ("从右到左", 2), ("从左到右", 3),
        ("向上", 4), ("向下", 5), ("顺时针", 6), ("逆时针", 7)
      };
      foreach (var direction in directions) {
        int value = direction.value;
        var item = new ToolStripMenuItem(direction.name) { Checked = runtime.Profile.Keyboard.Animation.Direction == value };
        item.Click += async (sender, args) => {
          bool success = await RunLightingCommandAsync(() => ApplyModifiedAnimationAsync(runtime, effect => effect.Direction = value));
          if (success)
            foreach (ToolStripMenuItem mi in directionMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == item;
        };
        directionMenu.DropDownItems.Add(item);
      }
      parentMenu.DropDownItems.Add(directionMenu);

      var brightMenu = new ToolStripMenuItem(Strings.LightingPerKeyBrightness);
      for (int b = 0; b <= 100; b += 25) {
        int brightness = b;
        var item = new ToolStripMenuItem($"{b}%") { Checked = runtime.Profile.Keyboard.Brightness == b };
        item.Click += async (sender, args) => {
          bool success = await RunLightingCommandAsync(() => runtime.SetBrightnessAsync(brightness));
          if (success)
            foreach (ToolStripMenuItem mi in brightMenu.DropDownItems.OfType<ToolStripMenuItem>()) mi.Checked = mi == item;
        };
        brightMenu.DropDownItems.Add(item);
      }
      parentMenu.DropDownItems.Add(brightMenu);

      var audioItem = new ToolStripMenuItem("真实音频灯效（WASAPI 200ms）") { Checked = runtime.IsAudioRunning };
      audioItem.Click += async (sender, args) => {
        bool success = await RunLightingCommandAsync(() => runtime.IsAudioRunning ? runtime.StopAudioAsync() : runtime.StartAudioAsync());
        if (success) audioItem.Checked = runtime.IsAudioRunning;
      };
      parentMenu.DropDownItems.Add(audioItem);

      var offItem = new ToolStripMenuItem(Strings.LightingOff);
      offItem.Click += async (sender, args) => await RunLightingCommandAsync(() => runtime.SetOffAsync());
      parentMenu.DropDownItems.Add(offItem);
    }

    private static Task<LightingResult> ApplyModifiedAnimationAsync(NotebookLightingRuntime runtime, Action<LightingEffectProfile> update) {
      LightingEffectProfile effect = runtime.CloneProfile().Keyboard.Animation;
      update(effect);
      return runtime.ApplyAnimationAsync(effect);
    }

    private static async Task<bool> RunLightingCommandAsync(Func<Task<LightingResult>> command) {
      try {
        LightingResult result = await command();
        if (!result.Success && !result.Cancelled) {
          Logger.Info("[WARN] " + result.Message);
          MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), result.Message,
            Strings.Error, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return result.Success;
      } catch (Exception ex) {
        Logger.Error("灯控命令失败：" + ex);
        MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), ex.Message,
          Strings.Error, MessageBoxButtons.OK, MessageBoxIcon.Error);
        return false;
      }
    }

    private static FanCurveForm activeFanCurveEditor;
    private static string activeFanCurveEditorPath;

    static string GetFanCurveEditorTitle(string fileName) {
      string modeName;
      string fileKey = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
      if (fileKey == "silent") modeName = Strings.FanSilentMode;
      else if (fileKey == "cool") modeName = Strings.FanCoolMode;
      else modeName = Strings.FanCustomMode;

      return $"{modeName}" + Strings.FanCurveEditorTitle;
    }

    static void CloseAllOpenForms() {
      var openForms = Application.OpenForms.Cast<Form>().ToList();
      foreach (Form form in openForms) {
        if (form == null || form.IsDisposed) continue;
        try {
          form.Close();
        } catch (Exception ex) {
          Logger.Error($"Failed to close open form '{form.Text}': {ex.Message}");
        }
      }
    }

    static void CloseOpenTrayMenus(ToolStripDropDown dropDown) {
      if (dropDown == null) return;

      foreach (ToolStripItem item in dropDown.Items) {
        var menuItem = item as ToolStripMenuItem;
        if (menuItem != null && menuItem.HasDropDownItems) {
          CloseOpenTrayMenus(menuItem.DropDown);
        }
      }

      if (dropDown.Visible) {
        try {
          dropDown.Close(ToolStripDropDownCloseReason.CloseCalled);
        } catch {
        }
      }
    }

    static void RefreshMenu() {
      if (trayIcon == null || trayIcon.ContextMenuStrip == null) return;
      CloseOpenTrayMenus(trayIcon.ContextMenuStrip);
      BuildTrayMenu(trayIcon.ContextMenuStrip);
      RestoreConfig();
    }

    // Generalized fan curve editor: handles cool.txt, silent.txt, and custom.txt.
    // "Save & Apply" saves the file, switches fanTable to the corresponding mode, reloads it, and updates checkmarks.
    static void ShowFanCurveEditor(string fileName) {
      string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
      string filePath = Path.Combine(baseDirectory, fileName);
      bool isSilent = fileName.IndexOf("silent", StringComparison.OrdinalIgnoreCase) >= 0;
      string windowTitle = GetFanCurveEditorTitle(fileName);

      try {
        if (activeFanCurveEditor != null && !activeFanCurveEditor.IsDisposed) {
          if (string.Equals(activeFanCurveEditorPath, filePath, StringComparison.OrdinalIgnoreCase)) {
            if (activeFanCurveEditor.WindowState == FormWindowState.Minimized) {
              activeFanCurveEditor.WindowState = FormWindowState.Normal;
            }
            activeFanCurveEditor.Show();
            activeFanCurveEditor.BringToFront();
            activeFanCurveEditor.Activate();
            return;
          }

          var oldEditor = activeFanCurveEditor;
          activeFanCurveEditor = null;
          activeFanCurveEditorPath = null;
          try { oldEditor.Close(); } catch { }
        }

        FanCurveProfile initialProfile;
        if (File.Exists(filePath)) {
          initialProfile = FanCurveProfile.Load(filePath);
        } else {
          initialProfile = CreateDefaultFanCurveProfile(isSilent);
        }

        int cpuMaximum = maxCPUTemp ?? 100;
        int gpuMaximum = maxGPUTemp ?? 90;
        int detectedMaximum = platformMaxFanSpeed ?? 5600;
        int fanMaximum = Math.Max(1000, (int)(Math.Ceiling(detectedMaximum * 1.1 / 100D) * 100D));
        var editor = new FanCurveForm(initialProfile, cpuMaximum, gpuMaximum, fanMaximum, filePath, windowTitle);
        activeFanCurveEditor = editor;
        activeFanCurveEditorPath = filePath;

        editor.FormClosed += (sender, args) => {
          if (ReferenceEquals(activeFanCurveEditor, editor)) {
            activeFanCurveEditor = null;
            activeFanCurveEditorPath = null;
          }

          if (editor.EditorResult == FanCurveEditorResult.SavedAndApplied) {
            string fanTableKey = System.IO.Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
            fanTable = fanTableKey;
            LoadFanConfig(fileName);
            SaveConfig("FanTable");
            string modeText =
                fanTableKey == "silent" ? Strings.FanSilentMode :
                fanTableKey == "cool" ? Strings.FanCoolMode :
                Strings.FanCustomMode;
            UpdateCheckedState("fanTableGroup", modeText);
          }
        };
        editor.Show();
        editor.BringToFront();
        editor.Activate();
      } catch (Exception ex) when (
          ex is IOException ||
          ex is UnauthorizedAccessException ||
          ex is InvalidDataException) {
        if (ReferenceEquals(activeFanCurveEditor, null)) {
          activeFanCurveEditorPath = null;
        }
        MessageBox.Show(
            Application.OpenForms.OfType<HelpForm>().FirstOrDefault(),
            Strings.FanCurveLoadFailed + Environment.NewLine + ex.Message,
            Strings.Error,
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
      }
    }


    static bool ApplyCustomFanConfig() {
      string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
      string coolFilePath = Path.Combine(baseDirectory, "cool.txt");
      string customFilePath = Path.Combine(baseDirectory, "custom.txt");

      try {
        if (!File.Exists(customFilePath)) {
          if (!File.Exists(coolFilePath))
            CreateDefaultFanCurveProfile(false).Save(coolFilePath);
          File.Copy(coolFilePath, customFilePath);
        }

        fanTable = "custom";
        LoadFanConfig("custom.txt");
        SaveConfig("FanTable");
        return true;
      } catch (Exception ex) when (
          ex is IOException ||
          ex is UnauthorizedAccessException ||
          ex is InvalidDataException) {
        MessageBox.Show(
            Application.OpenForms.OfType<HelpForm>().FirstOrDefault(),
            Strings.FanCurveLoadFailed + Environment.NewLine + ex.Message,
            Strings.Error,
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        return false;
      }
    }

    static ToolStripMenuItem CreateMenuItem(string text, string group, EventHandler action, bool isChecked, string toolTip = null) {
      var item = new ToolStripMenuItem(text) {
        Tag = group,
        Checked = isChecked, // Set initial checked state
        ToolTipText = toolTip   // 设置提示文本
      };
      item.Click += (s, e) => {
        if (item.Text == Strings.DbUnlocked) {
          if (IsAbove50Series()) {
            MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.DbNo50Series, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DBVersion = 2;
            countDB = 0;
            performanceControlMenu.Enabled = true;
            performanceControlMenu.ToolTipText = "";
            SaveConfig("DBVersion");
            UpdateCheckedState("DBGroup", Strings.DbNormal);
            return;
          }

          if (!powerOnline) {
            MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.PleaseConnectAC, Strings.Hint, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DBVersion = 2;
            countDB = 0;
            performanceControlMenu.Enabled = true;
            performanceControlMenu.ToolTipText = "";
            SaveConfig("DBVersion");
            UpdateCheckedState("DBGroup", Strings.DbNormal);
            return;
          }
          if (!CheckDBVersion(1)) {
            DBVersion = 2;
            countDB = 0;
            performanceControlMenu.Enabled = true;
            performanceControlMenu.ToolTipText = "";
            SaveConfig("DBVersion");
            UpdateCheckedState("DBGroup", Strings.DbNormal);
            return;
          }
          if (MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.PerfDbUnlockWarning, Strings.DbUnlockTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) {
            if (!ChangeDBVersion(1)) {
              DBVersion = 2;
              countDB = 0;
              ChangeDBState(true);
              performanceControlMenu.Enabled = true;
              performanceControlMenu.ToolTipText = "";
              SaveConfig("DBVersion");
              UpdateCheckedState("DBGroup", Strings.DbNormal);
              MessageBox.Show(Application.OpenForms.OfType<HelpForm>().FirstOrDefault(), Strings.DbDriverChangeFailed, Strings.Error, MessageBoxButtons.OK, MessageBoxIcon.Error);
              return;
            }

            DBVersion = 1;
            countDB = countDBInit;
            // 启用DB驱动
            ChangeDBState(true);
            SetGpuPowerState(true, true);
            performanceControlMenu.Enabled = false;
            performanceControlMenu.ToolTipText = Strings.UnavailableReasonTip(countDB + 1);
            SaveConfig("DBVersion");
          } else {
            return;
          }
        }
        if (item.Text == Strings.DbNormal && !CheckDBVersion(2))
          return;
        if (item.Text == Strings.IconCustom && !CheckCustomIcon())
          return;

        action(s, e); // Perform the original action
        if (group != null) {
          if (skipCheckedUpdate) {
            skipCheckedUpdate = false;
          } else {
            UpdateCheckedState(group, null, item);
          }
        }
      };
      return item;
    }

    /// <summary>
    /// 将 GetSensorTemperature 的返回值格式化为显示字符串。
    /// &lt;= 0 → 不支持；== 1 → 连接断开；其他 → "xx°C"
    /// </summary>
    static string FormatSensorTemperature(int value) {
      if (value <= 0) return Strings.SysSensorUnsupported;
      if (value == 1) return Strings.SysSensorDisconnected;
      return $"{value} ℃";
    }

    static void UpdateCheckedState(string group, string itemText = null, ToolStripMenuItem menuItemToCheck = null) {
      if (menuItemToCheck == null) {
        // 先尝试匹配相同 group 和名称的选项，防止不同菜单组出现同名冲突（如都有“开启”/“关闭”）
        ToolStripMenuItem FindExact(ToolStripItemCollection items) {
          foreach (ToolStripMenuItem item in items.OfType<ToolStripMenuItem>()) {
            if (item.Text == itemText && string.Equals(item.Tag as string, group)) return item;
            if (item.HasDropDownItems) {
              var found = FindExact(item.DropDownItems);
              if (found != null) return found;
            }
          }
          return null;
        }

        menuItemToCheck = FindExact(trayIcon.ContextMenuStrip.Items) ?? FindMenuItem(trayIcon.ContextMenuStrip.Items, itemText);

        if (menuItemToCheck == null)
          return;
      }

      void UpdateMenuItemsCheckedState(ToolStripItemCollection items, ToolStripMenuItem clicked) {
        foreach (ToolStripMenuItem menuItem in items.OfType<ToolStripMenuItem>()) {
          // 检查是否属于同一个组
          if (menuItem.Tag as string == group) {
            menuItem.Checked = (menuItem == clicked);
          }
          // 如果当前项有子菜单，递归调用处理子菜单项
          if (menuItem.HasDropDownItems) {
            UpdateMenuItemsCheckedState(menuItem.DropDownItems, clicked);
          }
        }
      }
      // 从ContextMenuStrip的根菜单项开始递归
      UpdateMenuItemsCheckedState(trayIcon.ContextMenuStrip.Items, menuItemToCheck);
    }

    static void SetMenuItemChecked(string group, string itemText, bool isChecked) {
      if (trayIcon?.ContextMenuStrip == null) return;

      ToolStripMenuItem FindExact(ToolStripItemCollection items) {
        foreach (ToolStripMenuItem item in items.OfType<ToolStripMenuItem>()) {
          if (item.Text == itemText && string.Equals(item.Tag as string, group)) return item;
          if (item.HasDropDownItems) {
            var found = FindExact(item.DropDownItems);
            if (found != null) return found;
          }
        }
        return null;
      }

      var menuItem = FindExact(trayIcon.ContextMenuStrip.Items);
      if (menuItem != null) menuItem.Checked = isChecked;
    }

    // 递归查找指定文本的菜单项
    static ToolStripMenuItem FindMenuItem(ToolStripItemCollection items, string itemText, int select = 2) {
      foreach (ToolStripMenuItem menuItem in items.OfType<ToolStripMenuItem>()) {
        if (menuItem.Text == itemText) {
          return menuItem;
        }

        if (menuItem.HasDropDownItems) {
          var foundItem = FindMenuItem(menuItem.DropDownItems, itemText);
          if (foundItem != null) {
            // 启用或禁用对应项
            if (select == 1)
              foundItem.Enabled = true;
            else if (select == 0)
              foundItem.Enabled = false;
            return foundItem;
          }
        }
      }
      return null;
    }

    /// <summary>
    /// 根据当前 appLanguage 值恢复语言菜单的勾选状态。
    /// 语言菜单项的 Tag 为 "languageGroup"，通过遍历而非文本匹配来找到对应项，
    /// 以免因多语言文本不一致导致匹配失败。
    /// </summary>
    static void RestoreLanguageChecked() {
      // 映射：语言代码 → 该语言下自己的显示文本
      string targetText;
      switch (appLanguage) {
        case "zh-TW": targetText = Strings.LangTraditional; break;
        case "en": targetText = Strings.LangEnglish; break;
        default: targetText = Strings.LangSimplified; break;
      }
      // 在菜单树中找到 languageGroup 中文本匹配的项并勾选
      void Walk(ToolStripItemCollection items) {
        foreach (ToolStripMenuItem mi in items.OfType<ToolStripMenuItem>()) {
          if ((mi.Tag as string) == "languageGroup") {
            mi.Checked = (mi.Text == targetText);
          }
          if (mi.HasDropDownItems) Walk(mi.DropDownItems);
        }
      }
      Walk(trayIcon.ContextMenuStrip.Items);
    }
  }
}
