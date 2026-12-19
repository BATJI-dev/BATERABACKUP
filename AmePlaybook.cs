using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace BATERABACKUP;

internal static class AmePlaybook
{
    internal static ProcessStartInfo Prepare(string folder, string options)
    {
        folder = Path.GetFullPath(folder);
        var configuration = Path.Combine(folder, "Configuration");
        if (!File.Exists(Path.Combine(folder, "playbook.conf")) ||
            !Directory.Exists(configuration) ||
            !Directory.EnumerateFiles(configuration).Any())
            throw new InvalidDataException("Выберите распакованную папку с playbook.conf и файлами в Configuration.");

        var engine = Path.Combine(AppContext.BaseDirectory, "AME", "TrustedUninstaller.CLI.exe");
        if (!File.Exists(engine))
            throw new FileNotFoundException("Рядом с BATERABACKUP отсутствует встроенная папка AME.");

        var startInfo = new ProcessStartInfo
        {
            FileName = engine,
            WorkingDirectory = Path.GetDirectoryName(engine)!,
            UseShellExecute = true,
            Verb = "runas"
        };
        startInfo.ArgumentList.Add(folder);

        var selected = options.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var option in selected)
        {
            if (option.Equals("Interprocess", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Interprocess — служебный аргумент AME.");
            startInfo.ArgumentList.Add(option);
        }
        // AME CLI 0.8.4 expects at least one option argument.
        if (selected.Length == 0)
            startInfo.ArgumentList.Add(string.Empty);

        return startInfo;
    }
}
