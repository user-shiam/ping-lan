// Ping's Windows installer. Built by scripts/Build-Installer.ps1 with the C# 5 compiler that ships with Windows.
// The same source makes Uninstall.exe, which is this program without the app inside it.
// It installs for the current user only, so it never needs administrator rights.
//
//   Ping-setup.exe                 installs or updates, with a window
//   Ping-setup.exe /quiet          the same without a window; exit code 0 means it worked
//   Uninstall.exe [/quiet]         removes the app, and keeps chats and received files
//   /name=Something                uses another name, so a test copy can sit beside the real one
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Ping Setup")]
[assembly: AssemblyProduct("Ping")]
[assembly: AssemblyCompany("Ping")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2")]

internal static class Setup
{
    private const string AppExe = "Ping.App.exe", UninstallExe = "Uninstall.exe", Payload = "app.zip";
    public static string Name = "Ping";
    public static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

    private static string Programs { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"); } }
    private static string Target { get { return Path.Combine(Programs, Name); } }
    private static string Shortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk"); } }
    private static string Key { get { return @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Name; } }

    [STAThread]
    private static int Main(string[] args)
    {
        var quiet = args.Contains("/quiet");
        var name = args.FirstOrDefault(a => a.StartsWith("/name="));
        if (name != null) Name = name.Substring(6);
        // The name becomes a folder that uninstalling deletes, so it must never lead anywhere else.
        if (Name.Trim() != Name || Name.Length == 0 || Name.Length > 40 || !Name.All(c => char.IsLetterOrDigit(c) || c == ' ')) return 2;
        var uninstall = Assembly.GetExecutingAssembly().GetManifestResourceInfo(Payload) == null;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (uninstall) return Uninstall(args, quiet);
            if (quiet) { Install(p => { }); return 0; }
            Application.Run(new SetupWindow());
            return 0;
        }
        catch (Exception ex)
        {
            if (quiet) File.WriteAllText(Path.Combine(Path.GetTempPath(), "Ping-setup.log"), ex.ToString());
            else MessageBox.Show(ex.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    public static void Install(Action<int> progress)
    {
        if (Directory.Exists(Target) && !File.Exists(Path.Combine(Target, AppExe)) && Directory.EnumerateFileSystemEntries(Target).Any())
            throw new IOException("The folder " + Target + " already holds something else. Move it, then run setup again.");
        // Unpack beside the installed copy and swap at the end, so a failed update leaves the old version working.
        string fresh = Target + ".new", old = Target + ".old";
        Delete(fresh); 
        if (Directory.Exists(Target)) Delete(old); else if (File.Exists(Path.Combine(old, AppExe))) Directory.Move(old, Target);
        try
        {
            Unpack(fresh, progress);
            CloseInstalled();
            var updating = Directory.Exists(Target);
            if (updating) Retry(() => Directory.Move(Target, old));
            try { Retry(() => Directory.Move(fresh, Target)); }
            catch { if (updating) Directory.Move(old, Target); throw; }
        }
        catch { try { Delete(fresh); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; }
        CreateShortcut();
        Register();
        // The new version is already in place. Anything still locked is cleared by the next update.
        try { Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        progress(100);
    }

    private static void Unpack(string folder, Action<int> progress)
    {
        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        using (var zip = new ZipArchive(Assembly.GetExecutingAssembly().GetManifestResourceStream(Payload), ZipArchiveMode.Read))
        {
            long total = Math.Max(1, zip.Entries.Sum(e => e.Length)), done = 0;
            foreach (var entry in zip.Entries)
            {
                var path = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', '\\')));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("This setup file is damaged. Download it again.");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (var from = entry.Open()) using (var to = File.Create(path)) from.CopyTo(to);
                done += entry.Length;
                progress((int)(done * 95 / total));
            }
        }
    }

    private static void CreateShortcut()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(Shortcut);
        link.TargetPath = Path.Combine(Target, AppExe);
        link.WorkingDirectory = Target;
        link.Description = "Chat with your devices";
        link.Save();
    }

    private static void Register()
    {
        var remove = "\"" + Path.Combine(Target, UninstallExe) + "\"" + (Name == "Ping" ? "" : " \"/name=" + Name + "\"");
        using (var key = Registry.CurrentUser.CreateSubKey(Key))
        {
            key.SetValue("DisplayName", Name);
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "Ping");
            key.SetValue("DisplayIcon", Path.Combine(Target, AppExe));
            key.SetValue("InstallLocation", Target);
            key.SetValue("UninstallString", remove);
            key.SetValue("QuietUninstallString", remove + " /quiet");
            key.SetValue("EstimatedSize", (int)(new DirectoryInfo(Target).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    private static int Uninstall(string[] args, bool quiet)
    {
        if (!args.Contains("/copied"))
        {
            if (!quiet && MessageBox.Show("Remove " + Name + " from this PC?\n\nYour chats and received files are kept.", Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 0;
            // A running program cannot delete itself, so a temporary copy does the work.
            var copy = Path.Combine(Path.GetTempPath(), "Ping-uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(Application.ExecutablePath, copy);
            using (var p = Process.Start(new ProcessStartInfo(copy, "/copied \"/name=" + Name + "\"" + (quiet ? " /quiet" : "")) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() })) { }
            return 0;
        }
        try
        {
            if (File.Exists(Path.Combine(Target, AppExe))) { CloseInstalled(); Delete(Target); }
            Delete(Target + ".old"); Delete(Target + ".new");
            File.Delete(Shortcut);
            Registry.CurrentUser.DeleteSubKeyTree(Key, false);
            // Ping adds this itself, for starting with Windows.
            using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) if (run != null) run.DeleteValue(Name, false);
            if (!quiet) MessageBox.Show(Name + " was removed. Your chats and received files are still on this PC.", Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & del \"" + Application.ExecutablePath + "\"") { CreateNoWindow = true, UseShellExecute = false });
        }
        return 0;
    }

    private static void Delete(string folder) { if (Directory.Exists(folder)) Retry(() => { if (Directory.Exists(folder)) Directory.Delete(folder, true); }); }

    // Ping's web view and virus scanners can hold files for a moment after Ping closes.
    private static void Retry(Action action)
    {
        for (var i = 0; ; i++)
        {
            try { action(); return; }
            catch (Exception ex) { if (i == 40 || !(ex is IOException || ex is UnauthorizedAccessException)) throw; Thread.Sleep(250); }
        }
    }

    public static List<Process> Running(bool installedOnly)
    {
        var mine = Process.GetCurrentProcess().SessionId;
        return Process.GetProcessesByName("Ping.App").Where(p =>
        {
            try { return p.SessionId == mine && (!installedOnly || p.MainModule.FileName.StartsWith(Target + "\\", StringComparison.OrdinalIgnoreCase)); }
            catch (Exception) { return false; }
        }).ToList();
    }

    private static void CloseInstalled() { Close(Running(true)); }

    // Closing the window only hides Ping in the tray, so it has to be stopped. Ping saves history in one step, so this cannot damage it.
    public static void Close(List<Process> running)
    {
        foreach (var p in running) { try { p.Kill(); p.WaitForExit(5000); } catch (InvalidOperationException) { } }
    }

    public static bool Installed { get { return File.Exists(Path.Combine(Target, AppExe)); } }
    public static void Open() { Process.Start(new ProcessStartInfo(Path.Combine(Target, AppExe)) { WorkingDirectory = Target }); }
}

internal sealed class SetupWindow : Form
{
    private readonly Label title = new Label(), text = new Label();
    private readonly ProgressBar bar = new ProgressBar();
    private readonly Button action = new Button(), cancel = new Button();
    private bool working, finished;

    public SetupWindow()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
        Text = Setup.Name + " Setup"; Font = new Font("Segoe UI", 9.75f); BackColor = Color.White; ForeColor = Color.FromArgb(24, 28, 27);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(460, 230);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        var picture = new PictureBox { Image = Icon.ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(28, 28, 44, 44) };
        title.Font = new Font("Segoe UI Semibold", 15f); title.Bounds = new Rectangle(86, 24, 346, 32);
        text.Bounds = new Rectangle(88, 60, 344, 66); text.ForeColor = Color.FromArgb(88, 97, 94);
        bar.Bounds = new Rectangle(28, 136, 404, 8); bar.Visible = false;
        action.Bounds = new Rectangle(302, 172, 130, 36); action.FlatStyle = FlatStyle.Flat; action.FlatAppearance.BorderSize = 0; action.BackColor = Color.FromArgb(11, 107, 77); action.ForeColor = Color.White; action.Font = new Font("Segoe UI Semibold", 9.75f);
        cancel.Bounds = new Rectangle(204, 172, 90, 36); cancel.FlatStyle = FlatStyle.Flat; cancel.FlatAppearance.BorderColor = Color.FromArgb(200, 206, 204); cancel.Text = "Cancel";
        title.Text = (Setup.Installed ? "Update " : "Install ") + Setup.Name;
        text.Text = "Version " + Setup.Version + (Setup.Installed ? "\nYour chats and paired devices are kept." : "\nInstalls for your account and adds Ping to Windows search.");
        action.Text = Setup.Installed ? "Update" : "Install";
        action.Click += async (s, e) => { if (finished) { Setup.Open(); Close(); } else await Run(); };
        cancel.Click += (s, e) => Close();
        FormClosing += (s, e) => e.Cancel = working;
        Controls.AddRange(new Control[] { picture, title, text, bar, action, cancel });
        AcceptButton = action; CancelButton = cancel; ActiveControl = action;
        ResumeLayout(false);
    }

    private async Task Run()
    {
        // A copy started from another folder would keep the port, and the installed one could not open.
        var running = Setup.Running(false);
        if (running.Count > 0)
        {
            if (MessageBox.Show(this, "Ping is open and has to close first. Transfers in progress continue when it opens again.", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            Setup.Close(running);
        }
        working = true; action.Enabled = cancel.Enabled = false; bar.Visible = true;
        title.Text = "Installing " + Setup.Name; text.Text = "This takes a few seconds.";
        try
        {
            await Task.Run(() => Setup.Install(p => BeginInvoke((Action)(() => bar.Value = p))));
            finished = true; bar.Visible = false; cancel.Text = "Close";
            title.Text = Setup.Name + " is ready"; text.Text = "To open it later, press the Windows key and type " + Setup.Name + "."; action.Text = "Open " + Setup.Name;
        }
        catch (Exception ex) { bar.Visible = false; title.Text = Setup.Name + " was not installed"; text.Text = ex.Message; action.Text = "Try again"; }
        working = false; action.Enabled = cancel.Enabled = true; action.Focus();
    }
}
