using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Loggepector.Models;
using Loggepector.Utils;

namespace Loggepector.Services;

public enum LogSourceKind { Standard, Big, RoundEnd }

public interface ILogSourceRouter
{
    LogSourceKind Identify(string path);
    Task OpenAsync(string path, Func<MapDownloadStage, CancellationToken, Task<bool>> confirm,
        CancellationToken token, IProgress<int>? progress = null);
}

public sealed class LogSourceRouter(IStandardLogLoader standard, IBigLogLoader big, IRoundEndLoader roundEnd) : ILogSourceRouter
{
    public LogSourceKind Identify(string path)
    {
        if (Directory.Exists(path)) return LogSourceKind.Big;
        if (Path.GetExtension(path).Equals(".7z", StringComparison.OrdinalIgnoreCase)) return LogSourceKind.Big;
        if (Path.GetFileName(path).Equals("round_end.html", StringComparison.OrdinalIgnoreCase)) return LogSourceKind.RoundEnd;
        if (Path.GetExtension(path).Equals(".log", StringComparison.OrdinalIgnoreCase)) return LogSourceKind.Standard;
        throw new NotSupportedException("Выберите .log, .7z, папку раунда или round_end.html.");
    }

    public Task OpenAsync(string path, Func<MapDownloadStage, CancellationToken, Task<bool>> confirm,
        CancellationToken token, IProgress<int>? progress = null) => Identify(path) switch
    {
        LogSourceKind.Standard => standard.OpenAsync(path, token, progress),
        LogSourceKind.Big => big.OpenAsync(path, confirm, token, progress),
        LogSourceKind.RoundEnd => roundEnd.OpenAsync(path, token),
        _ => throw new InvalidOperationException()
    };
}

public interface IBigLogLoader
{
    Task OpenAsync(string path, Func<MapDownloadStage, CancellationToken, Task<bool>> confirm,
        CancellationToken token, IProgress<int>? progress);
}

public sealed class BigLogLoader(ILogService data, IBigLogService big) : IBigLogLoader
{
    public Task OpenAsync(string path, Func<MapDownloadStage, CancellationToken, Task<bool>> confirm,
        CancellationToken token, IProgress<int>? progress) => Task.Run(async () =>
    {
        var result = await big.LoadAsync(path, confirm, progress, token).ConfigureAwait(false);
        data.Replace(result, token);
        progress?.Report(100);
    }, token);
}

public interface IRoundEndLoader
{
    Task OpenAsync(string path, CancellationToken token);
}

public sealed class RoundEndLoader(ILogService data) : IRoundEndLoader
{
    public async Task OpenAsync(string path, CancellationToken token)
    {
        var html = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        data.AttachRoundEnd(html);
    }
}

public interface IStandardLogLoader
{
    Task OpenAsync(string path, CancellationToken token, IProgress<int>? progress);
}

public sealed class StandardLogLoader(ILogService data) : IStandardLogLoader
{
    private static readonly Regex GarbageShutdown = new(
        @"^\[[^\]\r\n]+\] DEBUG:\s*Shutting down Garbage subsystem\.\.\.[ \t]*$", RegexOptions.Compiled);
    private static readonly Regex DebugObjectStart = new(
        @"^\[[^\]\r\n]+\] DEBUG:\s*\{", RegexOptions.Compiled);
    public Task OpenAsync(string path, CancellationToken token, IProgress<int>? progress) => Task.Run(async () =>
    {
        var parsed = await ParseAsync(path, token, progress).ConfigureAwait(false);
        data.Replace(parsed, token);
        progress?.Report(100);
    }, token);

    private static async Task<BigLogData> ParseAsync(string path, CancellationToken cancellationToken, IProgress<int>? progress)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
        var blocks = new List<(string Text, int Line)>();
        string? entryText = null;
        StringBuilder? text = null;
        var entryStartLine = 0;
        var sourceLineNumber = 0;
        var fileLength = stream.Length;
        var garbageReportPending = false;
        var skipEntry = false;
        var reportedProgress = -1;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var isContinuation = line is { Length: >= 3 } && line[0] == ' ' && line[1] == '-' && line[2] == ' ';
            if (line is null || (!isContinuation && LogHeader.HasTimestampHeader(line.AsSpan())))
            {
                if (!skipEntry && entryText is not null)
                    blocks.Add((text?.ToString() ?? entryText, entryStartLine));
                if (line is null)
                    break;
                entryStartLine = sourceLineNumber + 1;
                entryText = line;
                text = null;
                skipEntry = garbageReportPending && DebugObjectStart.IsMatch(line);
                garbageReportPending = GarbageShutdown.IsMatch(line);
            }
            else if (entryText is not null && !skipEntry)
            {
                text ??= new StringBuilder(entryText);
                text.Append('\n').Append(line);
            }
            sourceLineNumber++;
            var currentProgress = (int)(stream.Position * 25 / Math.Max(1, fileLength));
            if (currentProgress != reportedProgress)
            {
                progress?.Report(currentProgress);
                reportedProgress = currentProgress;
            }
        }
        var parsed = new ILogEntry?[blocks.Count];
        var completed = 0;
        var progressGate = new object();
        Parallel.For(0, blocks.Count, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4)
        }, index =>
        {
            var block = blocks[index];
            parsed[index] = LogEntryParser.Parse(block.Text, block.Line);
            var done = Interlocked.Increment(ref completed);
            if (progress is not null && (done & 255) == 0)
                lock (progressGate)
                {
                    var current = 25 + (int)((long)Volatile.Read(ref completed) * 55 / Math.Max(1, blocks.Count));
                    if (current > reportedProgress)
                    {
                        progress.Report(current);
                        reportedProgress = current;
                    }
                }
        });
        var entries = new List<ILogEntry>(parsed.Length);
        foreach (var entry in parsed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is not null)
                entries.Add(entry);
        }
        progress?.Report(90);

        var roundEndPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "round_end_data.html");
        var roundEndHtml = File.Exists(roundEndPath)
            ? await File.ReadAllTextAsync(roundEndPath, cancellationToken).ConfigureAwait(false) : null;
        return new BigLogData(entries, null, Array.Empty<string>(), roundEndHtml);
    }

}
