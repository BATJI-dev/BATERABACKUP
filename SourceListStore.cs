using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BATERABACKUP;

internal sealed class SourceListStore(string path)
{
    internal string[] Load()
    {
        try
        {
            using var stream = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize<string[]>(stream)
                ?? throw new InvalidDataException("Список источников пуст или повреждён.");
            if (saved.Any(item => string.IsNullOrWhiteSpace(item) || !Path.IsPathFullyQualified(item)))
                throw new InvalidDataException("Список источников содержит недопустимый путь.");
            return saved.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal void Save(IReadOnlyCollection<string> sources)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
                JsonSerializer.Serialize(stream, sources);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
