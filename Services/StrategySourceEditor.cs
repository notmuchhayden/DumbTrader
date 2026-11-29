using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace DumbTrader.Services;

internal static class StrategySourceEditor
{
    internal static void Open(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("전략 파일을 찾을 수 없습니다.", path);
        Win32Exception? failure = null;
        foreach (var executable in Editors().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var process = Process.Start(CreateStartInfo(executable, path));
                return;
            }
            catch (Win32Exception ex) { failure = ex; }
        }
        throw new InvalidOperationException(failure?.Message ?? "편집기를 찾을 수 없습니다.", failure);
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, string path)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false };
        info.ArgumentList.Add(path);
        return info;
    }

    private static IEnumerable<string> Editors()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programDirectories = new[]
        {
            Environment.GetEnvironmentVariable("ProgramW6432"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        var standardPaths = new[] { Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe") }
            .Concat(programDirectories.Where(path => !string.IsNullOrWhiteSpace(path))
                .SelectMany(path => new[] { Path.Combine(path!, "Microsoft VS Code", "Code.exe"),
                    Path.Combine(path!, "Notepad++", "notepad++.exe") }));
        return RegisteredEditors().Concat(standardPaths).Where(File.Exists)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe"));
    }

    private static IEnumerable<string> RegisteredEditors()
    {
        foreach (var name in new[] { "Code.exe", "notepad++.exe" })
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{name}");
            if (key?.GetValue(null) is string path && Path.IsPathFullyQualified(path.Trim('"')))
                yield return path.Trim('"');
        }
    }
}
