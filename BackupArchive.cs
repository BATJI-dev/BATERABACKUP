using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Text;

namespace BATERABACKUP;

internal static class BackupArchive
{
    private static readonly byte[] Signature = "BATERABACKUP\0\x01"u8.ToArray();

    internal static void Create(IReadOnlyList<string> sources, string destination,
        IProgress<string> progress, CancellationToken token)
    {
        destination = Path.GetFullPath(destination);
        foreach (var source in sources)
        {
            if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase) ||
                Path.GetRelativePath(source, destination) is var relative &&
                relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !Path.IsPathRooted(relative))
                throw new IOException("Сохраните архив за пределами выбранных источников.");
        }

        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            {
                stream.Write(Signature);
                using var compressed = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true);
                using var writer = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true);
                foreach (var source in sources)
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
                    if (name.Length == 0)
                        name = "Диск " + source[0];
                    var unique = name;
                    for (var index = 2; !names.Add(unique); index++)
                        unique = $"{name} ({index})";
                    Add(writer, source, unique, progress, token);
                }
                writer.Write((byte)0);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void Add(BinaryWriter writer, string source, string name,
        IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(source);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Символическая ссылка или точка подключения: {source}");

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            writer.Write((byte)1);
            writer.Write(name);
            foreach (var child in Directory.EnumerateFileSystemEntries(source))
                Add(writer, child, name + "/" + Path.GetFileName(child), progress, token);
            return;
        }

        progress.Report(name);
        using var input = File.OpenRead(source);
        writer.Write((byte)2);
        writer.Write(name);
        writer.Write(File.GetLastWriteTimeUtc(source).Ticks);
        writer.Write(input.Length);
        CopyExactly(input, writer.BaseStream, input.Length, token);
    }

    internal static string Restore(string archivePath, string parent,
        IProgress<string> progress, CancellationToken token)
    {
        var name = Path.GetFileNameWithoutExtension(archivePath);
        var destination = Path.Combine(parent, name + " — восстановлено");
        var temporary = Path.Combine(parent, ".baterabackup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            using var stream = File.OpenRead(archivePath);
            Span<byte> header = stackalloc byte[Signature.Length];
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
                header.SequenceEqual(Signature))
            {
                RestoreBinary(stream, temporary, progress, token);
            }
            else
            {
                stream.Position = 0;
                RestoreZip(stream, temporary, progress, token);
            }

            token.ThrowIfCancellationRequested();
            for (var index = 2; Directory.Exists(destination) || File.Exists(destination); index++)
                destination = Path.Combine(parent, $"{name} — восстановлено ({index})");
            Directory.Move(temporary, destination);
            return destination;
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }
    }

    private static void RestoreZip(Stream stream, string temporary, IProgress<string> progress, CancellationToken token)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var normalized = entry.FullName.Replace('\\', '/');
            var directory = normalized.EndsWith('/');
            var parts = normalized.TrimEnd('/').Split('/');
            foreach (var part in parts)
                ValidatePart(part);

            var path = Path.Combine(temporary, Path.Combine(parts));
            if (directory)
            {
                Directory.CreateDirectory(path);
                continue;
            }

            progress.Report(normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var input = entry.Open())
            using (var output = new FileStream(path, FileMode.CreateNew))
            {
                Copy(input, output, token);
                if (output.Length != entry.Length)
                    throw new InvalidDataException($"Неверный размер файла: {normalized}");
            }
            File.SetLastWriteTime(path, entry.LastWriteTime.LocalDateTime);
        }

        token.ThrowIfCancellationRequested();
    }

    private static void RestoreBinary(Stream stream, string destination, IProgress<string> progress, CancellationToken token)
    {
        using var compressed = new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new BinaryReader(compressed, Encoding.UTF8, leaveOpen: true);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var kind = reader.ReadByte();
            if (kind == 0)
            {
                if (compressed.ReadByte() != -1)
                    throw new InvalidDataException("После конца резервной копии найдены лишние данные.");
                return;
            }

            if (kind is not (1 or 2))
                throw new InvalidDataException("Неизвестный тип записи в резервной копии.");

            var name = reader.ReadString();
            var parts = name.Split('/');
            foreach (var part in parts)
                ValidatePart(part);

            var path = Path.Combine(destination, Path.Combine(parts));
            if (kind == 1)
            {
                Directory.CreateDirectory(path);
                continue;
            }

            var modified = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            var length = reader.ReadInt64();
            if (length < 0)
                throw new InvalidDataException("Недопустимый размер файла.");

            progress.Report(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = new FileStream(path, FileMode.CreateNew))
                CopyExactly(compressed, output, length, token);
            File.SetLastWriteTimeUtc(path, modified);
        }
    }

    private static void CopyExactly(Stream input, Stream output, long length, CancellationToken token)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (length > 0)
            {
                token.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
                if (read == 0)
                    throw new EndOfStreamException("Данные файла закончились раньше ожидаемого.");
                output.Write(buffer, 0, read);
                length -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ValidatePart(string part)
    {
        if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':'))
            throw new InvalidDataException("Архив содержит недопустимый путь.");

        var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
            "0123456789¹²³".Contains(stem[3]))
            throw new InvalidDataException("Архив содержит зарезервированное имя Windows.");
    }

    private static void Copy(Stream input, Stream output, CancellationToken token)
    {
        input.CopyToAsync(output, token).GetAwaiter().GetResult();
    }
}


