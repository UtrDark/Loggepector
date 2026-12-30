using System;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Loggepector.Services;

internal static class ReleaseInstaller
{
    internal static Uri? FindAsset(JsonElement release, Uri repository, string tag, string? mode)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())) return null;
        var platform = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        var extension = OperatingSystem.IsWindows() ? "zip" : "tar.gz";
        var package = $"Loggepector-{platform}-{(mode ?? "singlefile")}.{extension}";
        var expected = $"https://github.com{repository.AbsolutePath.TrimEnd('/')}/releases/download/{Uri.EscapeDataString(tag)}/{package}";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
            if (asset.GetProperty("browser_download_url").GetString() == expected)
                return new Uri(expected);
        return null;
    }

    internal static async Task PrepareAsync(Uri asset, CancellationToken token)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Путь приложения недоступен.");
        var name = OperatingSystem.IsWindows() ? "Loggepector.exe" : "Loggepector";
        if (!Path.GetFileName(executable).Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Обновление поддерживается для распакованной сборки Loggepector.");
        var workspace = Directory.CreateTempSubdirectory("loggepector-update-").FullName;
        try
        {
            var package = Path.Combine(workspace, "package");
            var staged = Directory.CreateDirectory(Path.Combine(workspace, "release")).FullName;
            using var http = new HttpClient();
            using var response = await http.GetAsync(asset, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var output = File.Create(package))
                await response.Content.CopyToAsync(output, token).ConfigureAwait(false);

            if (OperatingSystem.IsWindows())
                ZipFile.ExtractToDirectory(package, staged);
            else
            {
                await using var input = File.OpenRead(package);
                await using var gzip = new GZipStream(input, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(gzip, staged, overwriteFiles: false, cancellationToken: token).ConfigureAwait(false);
            }

            var helper = Path.Combine(staged, name);
            if (!File.Exists(helper) || !File.Exists(Path.Combine(staged, "build-info.json")))
                throw new InvalidDataException("Архив не содержит сборку Loggepector.");
            using var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(staged, "build-info.json"), token).ConfigureAwait(false));
            if (!metadata.RootElement.TryGetProperty("updateProtocol", out var protocol) || protocol.GetInt32() != 1)
                throw new InvalidDataException("Этот релиз нужно установить вручную. Он не поддерживает автоматическое обновление.");
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(helper) { WorkingDirectory = staged, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--apply-update");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add(executable);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить установщик.");
        }
        catch
        {
            Directory.Delete(workspace, true);
            throw;
        }
    }

    internal static void Apply(int parentId, string executable)
    {
        Process? parent;
        try { parent = Process.GetProcessById(parentId); }
        catch (ArgumentException) { parent = null; }
        using (parent)
            if (parent is not null && !parent.WaitForExit(60_000)) return;

        var source = AppContext.BaseDirectory;
        var target = Path.GetDirectoryName(executable)!;
        var backup = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source))!, "backup")).FullName;
        var changes = new System.Collections.Generic.List<(string Path, string? Backup)>();
        var errorPath = Path.Combine(target, "update-error.txt");
        try
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                string? saved = null;
                if (File.Exists(destination))
                {
                    saved = Path.Combine(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    File.Copy(destination, saved);
                }
                changes.Add((destination, saved));
                File.Copy(file, destination, overwrite: true);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(file));
            }
            File.Delete(errorPath);
        }
        catch (Exception exception)
        {
            var errors = new System.Collections.Generic.List<string> { exception.ToString() };
            foreach (var change in changes.AsEnumerable().Reverse())
            {
                try
                {
                    if (change.Backup is null) File.Delete(change.Path);
                    else File.Copy(change.Backup, change.Path, overwrite: true);
                }
                catch (Exception rollbackError) { errors.Add(rollbackError.ToString()); }
            }
            try { File.WriteAllLines(errorPath, errors); }
            catch (Exception reportError)
            {
                File.WriteAllLines(Path.Combine(backup, "update-error.txt"), errors.Append(reportError.ToString()));
            }
        }
        using var restarted = Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = target,
            UseShellExecute = false
        });
    }
}
