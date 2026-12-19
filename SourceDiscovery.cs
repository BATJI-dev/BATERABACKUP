using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace BATERABACKUP;

internal sealed record BackupCandidate(string Name, string Kind, string Path);

[SupportedOSPlatform("windows")]
internal static class SourceDiscovery
{
    private static readonly EnumerationOptions Enumeration = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    internal static IReadOnlyList<BackupCandidate> Scan(CancellationToken token)
    {
        var found = new Dictionary<string, BackupCandidate>(StringComparer.OrdinalIgnoreCase);
        var apps = new List<(string Name, string Path, bool Game)>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var savedGames = Path.Combine(profile, "Saved Games");

        void Add(string name, string kind, string path)
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(path))
            {
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                found.TryAdd(path, new(name, kind, path));
            }
        }

        void Installed(string name, string path, bool game)
        {
            if (string.IsNullOrWhiteSpace(name) || !Directory.Exists(path))
                return;
            apps.Add((name, path, game));
            Add(name, game ? "Игра" : "Программа", path);
        }

        using var steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        var steam = steamKey?.GetValue("SteamPath") as string ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steam };
        foreach (Match match in Regex.Matches(Read(Path.Combine(steam, "steamapps", "libraryfolders.vdf")), @"""path""\s+""([^""]+)"""))
            libraries.Add(match.Groups[1].Value.Replace(@"\\", @"\"));

        foreach (var library in libraries)
        foreach (var file in Files(Path.Combine(library, "steamapps"), "appmanifest_*.acf"))
        {
            token.ThrowIfCancellationRequested();
            var data = Read(file);
            var name = Field(data, "name");
            var directory = Field(data, "installdir");
            if (directory.Length > 0 && directory == Path.GetFileName(directory) && directory is not ("." or ".."))
                Installed(name, Path.Combine(library, "steamapps", "common", directory), true);
            var id = Field(data, "appid");
            if (uint.TryParse(id, out _) && name.Length > 0)
                foreach (var account in Folders(Path.Combine(steam, "userdata")))
                    Add(name, "Данные Steam", Path.Combine(account, id));
        }

        var epic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        foreach (var path in Files(epic, "*.item"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var manifest = JsonDocument.Parse(Read(path));
                if (manifest.RootElement.TryGetProperty("DisplayName", out var name) &&
                    manifest.RootElement.TryGetProperty("InstallLocation", out var directory) &&
                    name.ValueKind == JsonValueKind.String && directory.ValueKind == JsonValueKind.String)
                    Installed(name.GetString()!, directory.GetString()!, true);
            }
            catch (JsonException) { }
        }

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var registry = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = registry.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null)
                continue;
            foreach (var key in uninstall.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                using var app = uninstall.OpenSubKey(key);
                if (app?.GetValue("DisplayName") is not string name || Equals(app.GetValue("SystemComponent"), 1))
                    continue;
                if (app.GetValue("InstallLocation") is string directory && Directory.Exists(directory.Trim('"')))
                    Installed(name, directory.Trim('"'), false);
                else
                    apps.Add((name, string.Empty, false));
            }
        }

        foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady))
        {
            var root = drive.RootDirectory.FullName;
            foreach (var container in Folders(root))
            {
                token.ThrowIfCancellationRequested();
                var label = Normalize(Path.GetFileName(container));
                var game = label.Contains("games") || label.Contains("игры") || label.Contains("repack");
                if (!game && !(label.Contains("portable") || label is "apps" or "programs" or "soft"))
                    continue;

                foreach (var folder in Folders(container))
                {
                    token.ThrowIfCancellationRequested();
                    if (LooksInstalled(folder))
                        Installed(Path.GetFileName(folder), folder, game);
                    else
                        foreach (var nested in Folders(folder).Where(LooksInstalled))
                            Installed(Path.GetFileName(nested), nested, game);
                }
            }
        }

        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.Combine(profile, "Downloads") })
        foreach (var folder in Folders(root))
        {
            token.ThrowIfCancellationRequested();
            if (LooksInstalled(folder))
                Installed(Path.GetFileName(folder), folder, game: false);
        }

        foreach (var folder in Folders(savedGames).Concat(Folders(Path.Combine(documents, "My Games"))))
            Add(Path.GetFileName(folder), "Сохранения игр", folder);

        Add("Minecraft Java", "Миры Minecraft", Path.Combine(appData, ".minecraft", "saves"));
        Add("Visual Studio Code", "Настройки программы", Path.Combine(appData, "Code", "User"));
        Add("OBS Studio", "Настройки программы", Path.Combine(appData, "obs-studio", "basic"));

        var aliases = new Dictionary<string, (string Name, bool Game)>(StringComparer.Ordinal);
        foreach (var app in apps)
        {
            token.ThrowIfCancellationRequested();
            foreach (var alias in new[] { Normalize(app.Name), Normalize(Path.GetFileName(app.Path)) })
                if (alias.Length >= 4 &&
                    (!aliases.TryGetValue(alias, out var existing) || app.Game && !existing.Game))
                    aliases[alias] = (app.Name, app.Game);

            if (app.Path.Length == 0)
                continue;
            foreach (var child in Folders(app.Path))
                if (Normalize(Path.GetFileName(child)) is "save" or "saves" or "savegames" or "saved" or "config" or "configs" or "profiles")
                    Add(app.Name, app.Game ? "Данные рядом с игрой" : "Настройки рядом с программой", child);
        }

        foreach (var root in new[] { appData, local, documents, Path.Combine(profile, "AppData", "LocalLow") })
        foreach (var folder in Folders(root))
        {
            token.ThrowIfCancellationRequested();
            if (MatchFolder(folder))
                continue;
            foreach (var child in Folders(folder))
                MatchFolder(child);
        }

        return found.Values.OrderBy(item => item.Kind).ThenBy(item => item.Name).ToArray();

        bool MatchFolder(string folder)
        {
            if (!aliases.TryGetValue(Normalize(Path.GetFileName(folder)), out var app))
                return false;
            Add(app.Name, app.Game ? "Возможные сохранения и настройки" : "Возможные настройки программы", folder);
            return true;
        }
    }

    private static string Normalize(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string Field(string data, string key) =>
        Regex.Match(data, $@"""{key}""\s+""([^""]*)""", RegexOptions.IgnoreCase).Groups[1].Value;

    private static bool LooksInstalled(string directory) =>
        Files(directory, "*.exe").Any(path =>
        {
            var name = Path.GetFileNameWithoutExtension(path);
            return !name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("install", StringComparison.OrdinalIgnoreCase);
        }) || Folders(directory).Where(path => Path.GetFileName(path) is "bin" or "Binaries" or "Win64")
            .Any(path => Files(path, "*.exe").Length > 0 ||
                         Folders(path).Any(child => Files(child, "*.exe").Length > 0));

    private static string[] Folders(string path)
    {
        try { return Directory.GetDirectories(path, "*", Enumeration); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static string[] Files(string path, string pattern)
    {
        try { return Directory.GetFiles(path, pattern, Enumeration); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static string Read(string path)
    {
        try { return new FileInfo(path).Length <= 4 * 1024 * 1024 ? File.ReadAllText(path) : ""; }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }
}

