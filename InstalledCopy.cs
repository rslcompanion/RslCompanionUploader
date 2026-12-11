using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace RslCompanionUploader;

/// <summary>
/// When the Store (MSIX) copy and the installer (Inno) copy are both installed, <b>the installer copy
/// wins</b>: a packaged launch that finds it hands its arguments to it and exits.
///
/// <para>Why a relay and not the registry: both copies claim <c>rslcompanion-extractor://</c> (the
/// exe under HKCU\Software\Classes, the package through its manifest), and with two handlers Windows
/// picks one itself or asks the user, remembering the answer in a hash-protected UserChoice no app may
/// write. So which copy a website button opens cannot be decided up front. Deciding it at launch makes
/// the answer the same every time, whichever copy Windows chose: the exe, with its own session and
/// settings, which is what someone who ran the installer is using.</para>
///
/// <para>The relay starts the exe <b>outside the package's runtime environment</b>
/// (<c>PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_OVERRIDE</c>). Started as an ordinary child it could
/// inherit the package's file and registry redirection and write its settings and saved session into
/// the Store copy's private folder instead of its own.</para>
/// </summary>
internal static class InstalledCopy
{
    /// <summary>Inno's AppId (installer/setup.iss) plus the <c>_is1</c> suffix it adds.</summary>
    private const string UninstallKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E0E4C6B-2B7D-4C43-9A31-5D9F6C1A7E42}_is1";

    private const string ExeName = "RslCompanionUploader.exe";

    /// <summary>
    /// Call first thing in <c>Main</c>. Returns true when this process handed the launch to the
    /// installer copy and must exit. Always false for the installer copy itself, and false whenever
    /// the relay could not start the other exe, so a launch is never lost to a failed hand-over.
    /// </summary>
    public static bool DeferToInstallerCopy(string[] args)
    {
        if (!PackagedAppInfo.IsPackaged) return false;

        var exe = FindInstallerExe();
        if (exe is null) return false;
        if (string.Equals(Path.GetFullPath(exe), Path.GetFullPath(Application.ExecutablePath),
                          StringComparison.OrdinalIgnoreCase))
            return false; // never relay to ourselves

        try
        {
            StartOutsidePackage(exe, args);
            return true;
        }
        catch
        {
            return false; // run as the Store copy rather than drop the launch
        }
    }

    /// <summary>The installer copy's exe, or null when it is not installed (or its files are gone).</summary>
    internal static string? FindInstallerExe()
    {
        // PrivilegesRequired=lowest installs per user (HKCU); an elevated "install for everyone"
        // writes HKLM. Check both, per-user first. setup.iss is a 32-bit-mode installer, so its HKLM
        // key lives in the 32-bit view (WOW6432Node); a 64-bit process must ask for that view.
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default),
                                             (RegistryHive.LocalMachine, RegistryView.Registry32) })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(UninstallKey);
                if (key?.GetValue("InstallLocation") is not string dir) continue;
                var exe = ExeIn(dir);
                if (exe is not null) return exe;
            }
            catch
            {
                // An unreadable key is a missing key.
            }
        }
        return null;
    }

    /// <summary>The exe inside an <c>InstallLocation</c> value, or null when it is not there.</summary>
    internal static string? ExeIn(string? installLocation)
    {
        if (string.IsNullOrWhiteSpace(installLocation)) return null;
        var exe = Path.Combine(installLocation.Trim().Trim('"'), ExeName);
        return File.Exists(exe) ? exe : null;
    }

    private static void StartOutsidePackage(string exe, string[] args)
    {
        var commandLine = new StringBuilder(Quote(exe));
        foreach (var a in args) commandLine.Append(' ').Append(Quote(a));

        if (TryCreateProcessBrokenAway(exe, commandLine.ToString())) return;

        // Older Windows without the attribute: a plain start still gets the launch there.
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }

    // Same quoting rules CommandLineToArgvW reverses, so the URI reaches Main as one argument.
    internal static string Quote(string s)
    {
        if (s.Length > 0 && s.IndexOfAny([' ', '\t', '"']) < 0) return s;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in s)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1);
            else sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    // --- CreateProcess with PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY ---------------------------

    private const int PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY = 0x00020012;
    private const uint PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_OVERRIDE = 0x04;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;

    private static bool TryCreateProcessBrokenAway(string exe, string commandLine)
    {
        nint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        var policy = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)) return false;
            try
            {
                Marshal.WriteInt32(policy, (int)PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_OVERRIDE);
                if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY,
                                               policy, sizeof(uint), 0, 0))
                    return false;

                var si = new STARTUPINFOEX { AttributeList = list };
                si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
                if (!CreateProcess(exe, new StringBuilder(commandLine), 0, 0, false,
                                   EXTENDED_STARTUPINFO_PRESENT, 0, Path.GetDirectoryName(exe),
                                   ref si, out var pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return true;
            }
            finally
            {
                DeleteProcThreadAttributeList(list);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(policy);
            Marshal.FreeHGlobal(list);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value,
                                                         nint size, nint previous, nint returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string? application, StringBuilder commandLine, nint processAttributes,
                                             nint threadAttributes, bool inheritHandles, uint creationFlags,
                                             nint environment, string? currentDirectory, ref STARTUPINFOEX startupInfo,
                                             out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
