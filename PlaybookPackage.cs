using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace BATERABACKUP;

internal static class PlaybookPackage
{
    internal static async Task Pack(string source, string destination)
    {
        if (!Path.GetExtension(destination).Equals(".apbx", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Укажите расширение .apbx для Playbook.");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Run(source, "a", "-t7z", "-pmalte", "--", temporary, "playbook.conf", @"Configuration\main.yml");
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static async Task<string> Extract(string path)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BATERABACKUP", "Playbooks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await Run(folder, "x", "-t7z", "-pmalte", "-y", "--", path);
            return folder;
        }
        catch
        {
            Directory.Delete(folder, recursive: true);
            throw;
        }
    }

    private static async Task Run(string directory, params string[] arguments)
    {
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
        if (!File.Exists(executable))
        {
            executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe");
            if (!File.Exists(executable))
                throw new FileNotFoundException("Для работы с .apbx установите 7-Zip.");
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new IOException("Не удалось запустить 7-Zip.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
            throw new InvalidDataException($"7-Zip завершился с кодом {process.ExitCode}. {stderr.Result.Trim()}");
    }
}
