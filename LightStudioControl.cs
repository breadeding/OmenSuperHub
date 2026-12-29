using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OmenSuperHub {
  // This window owns the temporary subscription. No new logon task or permanent WMI registration.
  internal sealed class LightStudioControl : Form {
    static LightStudioControl instance;
    readonly IStudioHost host;
    readonly Label details = new Label { AutoSize = false };
    readonly Label mode = new Label { AutoSize = false };
    readonly Button stop = new Button { Text = Strings.StudioStop };
    readonly Button start = new Button { Text = Strings.StudioStart };
    readonly Button release = new Button { Text = Strings.StudioRelease };
    readonly Button refresh = new Button { Text = Strings.StudioRefresh };
    readonly CheckBox keep = new CheckBox { Text = Strings.StudioHold, Checked = true, AutoSize = true };
    IDisposable listener;
    bool busy, pending;
    string failure;

    public static void Open(bool standalone = false) {
      if (instance != null && !instance.IsDisposed) {
        instance.WindowState = FormWindowState.Normal;
        instance.Activate();
        return;
      }
      // The full OSH and the light-only entry must not compete over the same two processes.
      bool created;
      var exclusive = new Mutex(false, @"Local\OSH.OMENLightStudio.Control", out created);
      if (!created) {
        exclusive.Dispose();
        MessageBox.Show(Strings.StudioAlreadyOpen, "OMEN Light Studio");
        return;
      }
      try {
        instance = new LightStudioControl(new StudioHost());
        instance.Disposed += (s, e) => exclusive.Dispose();
        if (standalone) Application.Run(instance);
        else instance.Show();
      } catch { exclusive.Dispose(); throw; }
    }

    internal LightStudioControl(IStudioHost host) {
      this.host = host;
      SuspendLayout();
      Text = "OMEN Light Studio  ·  OSH";
      Icon = Properties.Resources.smallfan;
      Font = new Font("Microsoft YaHei UI", 9.5f);
      StartPosition = FormStartPosition.CenterScreen;
      FormBorderStyle = FormBorderStyle.FixedSingle;
      MaximizeBox = false;
      ClientSize = new Size(566, 253);
      BackColor = Color.White;
      mode.Font = new Font(Font.FontFamily, 13f, FontStyle.Bold);
      mode.SetBounds(22, 17, 427, 32);
      details.SetBounds(23, 54, 520, 27);
      refresh.SetBounds(453, 17, 91, 30);
      keep.Location = new Point(21, 92);
      var hint = new Label { Text = Strings.StudioHint, ForeColor = Color.DimGray };
      hint.SetBounds(23, 122, 520, 65);
      stop.SetBounds(22, 193, 210, 39);
      start.SetBounds(242, 193, 162, 39);
      release.SetBounds(414, 193, 130, 39);
      Controls.AddRange(new Control[] { mode, details, refresh, keep, hint, stop, start, release });
      stop.Tag = AppTheme.PreserveColorsTag;
      stop.FlatStyle = FlatStyle.Flat;
      stop.BackColor = Color.FromArgb(22, 72, 110);
      stop.ForeColor = Color.White;
      stop.FlatAppearance.BorderSize = 0;
      AutoScaleDimensions = new SizeF(96, 96);
      AutoScaleMode = AutoScaleMode.Dpi;
      ResumeLayout(true);
      AppTheme.Apply(this);
      stop.Click += async (s, e) => await Apply(false);
      start.Click += async (s, e) => await Apply(true);
      release.Click += (s, e) => { Release(); Display(); };
      refresh.Click += (s, e) => { failure = null; Display(); };
      Shown += (s, e) => Display();
      Activated += (s, e) => Display();
      FormClosing += (s, e) => {
        if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
      };
    }

    protected override void Dispose(bool disposing) {
      if (disposing) Release();
      base.Dispose(disposing);
    }
    void Release() {
      var old = listener;
      listener = null;
      pending = false;
      old?.Dispose();
    }
    void Display() {
      if (IsDisposed) return;
      stop.Enabled = start.Enabled = refresh.Enabled = !busy;
      release.Enabled = !busy && listener != null;
      keep.Enabled = !busy && listener == null;
      if (busy) return;
      try {
        StudioState state = host.Read();
        details.Text = Strings.StudioBackground + (state.Background ? Strings.StudioRunning : Strings.StudioStopped) +
                       Strings.StudioHelper + (state.Helper ? Strings.StudioRunning : Strings.StudioStopped);
        mode.Text = listener != null ? (state.Any ? Strings.StudioStoppingAgain :
          listener is System.Windows.Forms.Timer ? Strings.StudioPolling : Strings.StudioHolding) :
                    state.Any ? Strings.StudioActive : Strings.StudioInactive;
        if (failure != null) mode.Text = Strings.StudioIncomplete;
        mode.ForeColor = failure != null ? (AppTheme.Palette.IsDark ? Color.Salmon : Color.Firebrick) : AppTheme.Palette.Text;
      } catch (Exception ex) {
        mode.Text = Strings.StudioUnavailable;
        details.Text = ex.Message;
      }
    }
    void QueueRestart(IDisposable owner, string error) {
      if (!IsHandleCreated || IsDisposed) return;
      try {
        BeginInvoke((Action)(async () => {
          if (owner != listener || listener == null || IsDisposed) return;
          if (error != null) {
            Release();
            failure = error;
            Display();
            MessageBox.Show(this, error, Text);
          } else if (busy) pending = true;
          else await Apply(false);
        }));
      } catch (InvalidOperationException) { /* Window closed during notification. */ }
    }

    internal async Task Apply(bool enable) {
      if (busy) return;
      busy = true;
      failure = null;
      mode.Text = enable ? Strings.StudioStarting : Strings.StudioStopping;
      Display();
      try {
        if (enable) {
          Release();
          await Task.Run(() => host.Start());
        } else {
          if (keep.Checked && listener == null) {
            try { listener = host.Watch(QueueRestart); }
            catch (Exception ex) {
              throw new InvalidOperationException(Strings.StudioMonitorError + ex.Message);
            }
          }
          await Task.Run(() => host.Stop());
        }
        for (int i = 0; i < (enable ? 40 : 12); ++i) {
          if (IsDisposed) return;
          var state = host.Read();
          if (enable ? state.Background && state.Helper : !state.Any) return;
          await Task.Delay(200);
        }
        throw new InvalidOperationException(enable ?
          Strings.StudioStartTimeout :
          Strings.StudioStopTimeout);
      } catch (Exception ex) {
        Release();
        failure = ex.Message;
        if (!IsDisposed) MessageBox.Show(this, failure, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
      } finally {
        busy = false;
        Display();
        if (!IsDisposed && pending && listener != null) {
          pending = false;
          QueueRestart(listener, null);
        }
      }
    }
  }

  internal struct StudioState {
    public bool Background, Helper;
    public bool Any => Background || Helper;
  }

  internal interface IStudioHost {
    StudioState Read();
    void Stop();
    void Start();
    IDisposable Watch(Action<IDisposable, string> handler);
  }

  internal sealed class StudioHost : IStudioHost {
    const string Background = "LightStudio-background";
    const string Helper = "LightStudioHelper";
    const string Family = "AD2F1837.OMENLightStudio_v10z8vjag6ke6";
    const string AppId = Family + "!AD2F1837.OMENLightStudio";
    static readonly string HelperPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
      @"HP\LightStudioHelper\LightStudioHelper.exe");
    readonly int session;
    internal StudioHost() {
      using (var current = Process.GetCurrentProcess()) session = current.SessionId;
    }

    IEnumerable<Process> InSession(string name) {
      foreach (var process in Process.GetProcessesByName(name)) {
        using (process) {
          bool ours;
          try { ours = process.SessionId == session; }
          catch (InvalidOperationException) { continue; }
          if (ours) yield return process;
        }
      }
    }
    public StudioState Read() => new StudioState {
      Background = InSession(Background).Any(), Helper = InSession(Helper).Any()
    };

    public IDisposable Watch(Action<IDisposable, string> handler) {
      var watcher = new ManagementEventWatcher(new WqlEventQuery(
        "SELECT * FROM Win32_ProcessStartTrace WHERE SessionID = " + session +
        " AND (ProcessName = '" + Background + ".exe' OR ProcessName = '" + Helper + ".exe')"));
      watcher.EventArrived += (s, e) => handler(watcher, null);
      watcher.Stopped += (s, e) => handler(watcher, Strings.StudioWatchEnded);
      try { watcher.Start(); return watcher; }
      catch (Exception ex) when (ex is UnauthorizedAccessException ||
          (ex is ManagementException mx && mx.ErrorCode == ManagementStatus.AccessDenied) ||
          ex.HResult == unchecked((int)0x80041003) || ex.HResult == unchecked((int)0x80070005)) {
        // Event trace providers may require additional privileges. Tick only during an explicit hold.
        watcher.Dispose();
        var timer = new System.Windows.Forms.Timer { Interval = 5000 };
        timer.Tick += (s, e) => {
          try { if (Read().Any) handler(timer, null); }
          catch (Exception error) { handler(timer, error.Message); }
        };
        timer.Start();
        return timer;
      }
      catch { watcher.Dispose(); throw; }
    }

    // Identify HP's package by its signed family, independent of the Store version.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetPackageFamilyName(IntPtr process, ref uint size, StringBuilder family);
    internal static bool Matches(string family, string image) =>
      string.Equals(family, Family, StringComparison.OrdinalIgnoreCase) &&
      string.Equals(Path.GetFileName(image), Background + ".exe", StringComparison.OrdinalIgnoreCase);

    static dynamic HelperTask() {
      dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
      service.Connect();
      dynamic task = service.GetFolder(@"\").GetTask(Helper);
      dynamic actions = task.Definition.Actions;
      if ((int)actions.Count != 1 || (int)actions[1].Type != 0 ||
          !string.Equals((string)actions[1].Path, HelperPath, StringComparison.OrdinalIgnoreCase) ||
          !string.IsNullOrWhiteSpace((string)actions[1].Arguments))
        throw new InvalidOperationException(Strings.StudioTaskChanged);
      return task;
    }

    public void Stop() {
      if (InSession("LightStudio-ui").Any())
        throw new InvalidOperationException(Strings.StudioEditorOpen);
      // Stop only the current session's running instance. Do not edit the shared logon task.
      foreach (var p in InSession(Helper)) {
        dynamic instances = HelperTask().GetInstances(0);
        for (int i = 1; i <= (int)instances.Count; ++i) {
          dynamic instance = instances[i];
          if ((int)instance.EnginePID == p.Id) instance.Stop();
        }
      }
      foreach (var p in InSession(Background)) {
        try {
          uint length = 128;
          var family = new StringBuilder((int)length);
          if (GetPackageFamilyName(p.Handle, ref length, family) != 0 ||
              !Matches(family.ToString(), p.MainModule.FileName))
            throw new InvalidOperationException(Strings.StudioUnverified);
          if (!p.CloseMainWindow() || !p.WaitForExit(900)) p.Kill();
        } catch (InvalidOperationException) when (p.HasExited) { }
      }
    }

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    class AppActivation { }
    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IApplicationActivationManager {
      void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId,
        [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint pid);
    }

    public void Start() {
      if (!InSession(Helper).Any()) {
        dynamic task = HelperTask();
        if (!(bool)task.Enabled) throw new InvalidOperationException(Strings.StudioTaskDisabled);
        task.RunEx(null, 4 /* TASK_RUN_USE_SESSION_ID */, session, null);
      }
      if (!InSession(Background).Any()) {
        var manager = (IApplicationActivationManager)new AppActivation();
        try { manager.ActivateApplication(AppId, null, 0, out _); }
        finally { Marshal.ReleaseComObject(manager); }
      }
    }
  }
}
