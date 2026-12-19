using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text;
using System.Xml.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace BATERABACKUP;

[SupportedOSPlatform("windows")]
internal static class WindowsSettings
{
    private static ReadOnlySpan<byte> Signature => "BATERABACKUP-WINDOWS\0\x01"u8;

    private sealed record Setting(string Path, string Name, RegistryValueKind Kind);
    private sealed record Entry(string Name, JsonElement Value);

    private static readonly Setting[] Supported =
    [
        new(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", RegistryValueKind.DWord),
        new(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", RegistryValueKind.DWord),
        new(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", RegistryValueKind.DWord),
        new(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", RegistryValueKind.DWord),
        new(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden", RegistryValueKind.DWord),
        new(@"Control Panel\Mouse", "MouseSensitivity", RegistryValueKind.String),
        new(@"Control Panel\Keyboard", "KeyboardSpeed", RegistryValueKind.String),
        new(@"Control Panel\Keyboard", "KeyboardDelay", RegistryValueKind.String)
    ];

    internal static async Task SavePlaybook(string path, RegistryKey root)
    {
        var yaml = new StringBuilder("title: Restore Windows settings\nactions:\n");
        var count = 0;
        foreach (var setting in Supported)
        {
            using var key = root.OpenSubKey(setting.Path);
            var value = key?.GetValue(setting.Name);
            if (value is null || key!.GetValueKind(setting.Name) != setting.Kind)
                continue;

            var data = Decode(setting, JsonSerializer.SerializeToElement(value));
            var type = setting.Kind == RegistryValueKind.DWord ? "REG_DWORD" : "REG_SZ";
            yaml.AppendLine(FormattableString.Invariant(
                $"  - !registryValue: {{path: 'HKCU\\{setting.Path}', value: '{setting.Name}', type: {type}, data: '{data}', scope: currentUser}}"));
            count++;
        }

        if (count == 0)
            throw new InvalidOperationException("В профиле не найдены поддерживаемые настройки.");

        var title = "BATERABACKUP Windows Settings";
        var config = new XElement("Playbook",
            new XElement("Name", title),
            new XElement("Title", title),
            new XElement("Username", "BATERABACKUP"),
            new XElement("ShortDescription", "Restore captured Windows preferences"),
            new XElement("Description", "Restores the captured registry preferences for the current user."),
            new XElement("Version", "1.0"),
            new XElement("UniqueId", Guid.NewGuid()),
            new XElement("UseKernelDriver", false));

        var folder = Directory.CreateTempSubdirectory("batera-playbook-").FullName;
        try
        {
            var configuration = Directory.CreateDirectory(Path.Combine(folder, "Configuration")).FullName;
            config.Save(Path.Combine(folder, "playbook.conf"));
            File.WriteAllText(Path.Combine(configuration, "main.yml"), yaml.ToString());
            await PlaybookPackage.Pack(folder, path);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    internal static int Restore(string path, RegistryKey root)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 16384)
            throw new InvalidDataException("Выберите .bin, созданный в разделе «Настройки Windows».");

        Span<byte> header = stackalloc byte[Signature.Length];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
            !header.SequenceEqual(Signature))
            throw new InvalidDataException("Выберите .bin, созданный в разделе «Настройки Windows».");

        var entries = JsonSerializer.Deserialize<Entry[]>(stream)
            ?? throw new InvalidDataException("Снимок не содержит настроек.");
        var changes = new Dictionary<Setting, object>();
        foreach (var entry in entries)
        {
            var setting = Supported.SingleOrDefault(item => item.Name == entry?.Name)
                ?? throw new InvalidDataException("Снимок содержит неизвестную настройку.");
            if (!changes.TryAdd(setting, Decode(setting, entry!.Value)))
                throw new InvalidDataException("Снимок содержит повторяющуюся настройку.");
        }

        if (changes.Count == 0)
            throw new InvalidDataException("Снимок не содержит настроек.");

        var rollback = new Stack<(Setting Setting, object? Value, RegistryValueKind Kind)>();
        try
        {
            foreach (var (setting, value) in changes)
            {
                using var key = root.CreateSubKey(setting.Path);
                var previous = key.GetValue(setting.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                rollback.Push((setting, previous, previous is null ? RegistryValueKind.Unknown : key.GetValueKind(setting.Name)));
                key.SetValue(setting.Name, value, setting.Kind);
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception>();
            while (rollback.TryPop(out var previous))
            {
                try
                {
                    using var key = root.OpenSubKey(previous.Setting.Path, writable: true);
                    if (previous.Value is null)
                        key?.DeleteValue(previous.Setting.Name, throwOnMissingValue: false);
                    else
                        key!.SetValue(previous.Setting.Name, previous.Value, previous.Kind);
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }
            }

            if (errors.Count != 0)
            {
                errors.Insert(0, failure);
                throw new AggregateException("Не удалось полностью отменить изменения настроек Windows.", errors);
            }
            throw;
        }

        return changes.Count;
    }

    private static object Decode(Setting setting, JsonElement value)
    {
        if (setting.Kind == RegistryValueKind.DWord && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number) &&
            (setting.Name == "Hidden" ? number is 1 or 2 : number is 0 or 1))
            return number;

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (setting.Kind == RegistryValueKind.String && int.TryParse(text, out var level) &&
            (setting.Name switch
            {
                "MouseSensitivity" => level is >= 1 and <= 20,
                "KeyboardSpeed" => level is >= 0 and <= 31,
                "KeyboardDelay" => level is >= 0 and <= 3,
                _ => false
            }))
            return level.ToString(System.Globalization.CultureInfo.InvariantCulture);

        throw new InvalidDataException($"Недопустимое значение настройки {setting.Name}.");
    }
}

