using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Workspaces;

namespace VelaShell.Plugin.Mongo.Transfer;

/// <summary>
/// 跑在 worker 进程里的导出 / 导入:游标、编码、写文件与批量写入都在这里,向导界面留在主进程。
/// 由 <see cref="MongoTransfer" /> 按类型名拉起,一个 worker 只跑一件事;不标 <see cref="VelaPluginAttribute" />。
/// </summary>
/// <remarks>
/// 操作:<c>export</c> / <c>import</c> 在后台开跑后立刻返回(宿主单次调用最多等 30 秒,导出导入常常远不止);
/// <c>poll</c> 最多等一小会儿,报告进度或结果;<c>cancel</c> 走与进程内相同的取消路径,
/// 让写了一半的 <c>.part</c> 文件照常删掉、导入照常交回部分结果,而不是直接杀进程。
/// </remarks>
public sealed class MongoTransferWorker : IPluginWorker
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cancel = new();
    private IPluginContext? _context;
    private Task<JsonElement>? _run;
    private JsonElement? _progress;
    private long _progressSequence;

    /// <inheritdoc />
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? payload, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case MongoTransfer.ExportMethod:
                {
                    ExportStart start = Read<ExportStart>(payload);
                    Start(async token =>
                    {
                        await using MongoConnection connection = await ConnectAsync(start.Connection, token).ConfigureAwait(false);
                        ExportResult result = await ExportRunner.RunAsync(connection, start.Job, new Reporter<ExportProgress>(Report), token).ConfigureAwait(false);
                        return JsonSerializer.SerializeToElement(result, TransferJson.Options);
                    });
                    return Empty;
                }
            case MongoTransfer.ImportMethod:
                {
                    ImportStart start = Read<ImportStart>(payload);
                    var loc = new Loc(_context?.Host.Locale ?? "en");
                    Start(async token =>
                    {
                        await using MongoConnection connection = await ConnectAsync(start.Connection, token).ConfigureAwait(false);
                        ImportResult result = await ImportRunner.RunAsync(connection, start.Job, loc, new Reporter<ImportProgress>(Report), token).ConfigureAwait(false);
                        return JsonSerializer.SerializeToElement(ImportOutcome.From(result), TransferJson.Options);
                    });
                    return Empty;
                }
            case MongoTransfer.PollMethod:
                return JsonSerializer.SerializeToElement(await PollAsync(Read<TransferPoll>(payload), cancellationToken).ConfigureAwait(false), TransferJson.Options);
            case MongoTransfer.CancelMethod:
                await _cancel.CancelAsync().ConfigureAwait(false);
                return Empty;
            default:
                throw new ArgumentException($"Unknown transfer worker operation '{method}'.", nameof(method));
        }
    }

    /// <inheritdoc />
    public async Task DeactivateAsync(CancellationToken cancellationToken)
    {
        await _cancel.CancelAsync().ConfigureAwait(false);
        if (_run is { } run)
        {
            // 让取消路径把 .part 删掉、错误报告收尾;宿主只给停用几秒,等不到就随进程一起走。
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private static JsonElement Empty => JsonSerializer.SerializeToElement(new { });

    private static T Read<T>(JsonElement? payload) =>
        payload is { } json ? json.Deserialize<T>(TransferJson.Options) ?? throw new ArgumentException("Empty transfer payload.")
            : throw new ArgumentException("Missing transfer payload.");

    private static Task<MongoConnection> ConnectAsync(TransferConnection connection, CancellationToken cancellationToken) =>
        MongoConnection.ConnectAsync(connection.Request, connection.Settings, cancellationToken);

    private void Start(Func<CancellationToken, Task<JsonElement>> work)
    {
        lock (_lock)
        {
            if (_run is not null)
            {
                throw new InvalidOperationException("This transfer worker already runs a job.");
            }
            CancellationToken token = _cancel.Token;
            _run = Task.Run(() => work(token), CancellationToken.None);
        }
    }

    private void Report<T>(T progress)
    {
        JsonElement json = JsonSerializer.SerializeToElement(progress, TransferJson.Options);
        lock (_lock)
        {
            _progress = json;
            _progressSequence++;
        }
    }

    private async Task<TransferStatus> PollAsync(TransferPoll poll, CancellationToken cancellationToken)
    {
        Task<JsonElement> run = _run ?? throw new InvalidOperationException("No transfer has been started.");
        if (!run.IsCompleted)
        {
            int wait = Math.Clamp(poll.WaitMs, 0, MongoTransfer.MaxPollWaitMs);
            await Task.WhenAny(run, Task.Delay(wait, cancellationToken)).ConfigureAwait(false);
        }
        JsonElement? progress;
        long sequence;
        lock (_lock)
        {
            progress = _progress;
            sequence = _progressSequence;
        }
        if (!run.IsCompleted)
        {
            return new(TransferState.Running, sequence, progress, null, null);
        }
        if (run.IsCompletedSuccessfully)
        {
            return new(TransferState.Completed, sequence, progress, run.Result, null);
        }
        Exception error = run.Exception?.GetBaseException() ?? new OperationCanceledException();
        return error is OperationCanceledException
            ? new(TransferState.Cancelled, sequence, progress, null, null)
            : new(TransferState.Failed, sequence, progress, null, error.Message);
    }

    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

/// <summary>
/// 主进程一侧的导出 / 导入入口:能起 worker 就交给 worker 跑,起不了(旧宿主、无宿主的测试、
/// 已到每插件 worker 上限、连接是凭连接串直接开的)就退回进程内,行为与迁移前一致。
/// </summary>
internal static class MongoTransfer
{
    internal const string ExportMethod = "export";
    internal const string ImportMethod = "import";
    internal const string PollMethod = "poll";
    internal const string CancelMethod = "cancel";

    /// <summary>一次 <c>poll</c> 在 worker 里最多等多久(远小于宿主单次调用的 30 秒上限)。</summary>
    internal const int MaxPollWaitMs = 1000;

    /// <summary>主进程每次 <c>poll</c> 请 worker 等多久:进度刷新与取消响应都在这个量级。</summary>
    private const int PollWaitMs = 250;

    /// <summary>发出取消后最多等多久让 worker 收尾(删 .part、关错误报告),超时就回收进程。</summary>
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(15);

    /// <summary>导出。</summary>
    public static async Task<ExportResult> ExportAsync(
        IPluginWorkers workers,
        IPluginLogger log,
        Loc loc,
        MongoConnection connection,
        ExportJob job,
        IProgress<ExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using IPluginWorkerClient? worker = await TryStartAsync(workers, log, connection, cancellationToken).ConfigureAwait(false);
        if (worker is null)
        {
            return await Task.Run(() => ExportRunner.RunAsync(connection, job, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        var start = new ExportStart(TransferConnection.Of(connection), job);
        TransferStatus status = await RunAsync(worker, loc, ExportMethod, JsonSerializer.SerializeToElement(start, TransferJson.Options),
            json => progress?.Report(json.Deserialize<ExportProgress>(TransferJson.Options)!), cancellationToken).ConfigureAwait(false);
        return status.State switch
        {
            TransferState.Completed => status.Result!.Value.Deserialize<ExportResult>(TransferJson.Options)!,
            TransferState.Cancelled => throw new OperationCanceledException(cancellationToken),
            _ => throw new MongoTransferException(status.Error ?? loc["Xfer_WorkerExited"])
        };
    }

    /// <summary>导入。取消与中途失败照旧收成部分结果(见 <see cref="ImportResult" />)。</summary>
    public static async Task<ImportResult> ImportAsync(
        IPluginWorkers workers,
        IPluginLogger log,
        Loc loc,
        MongoConnection connection,
        ImportJob job,
        IProgress<ImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using IPluginWorkerClient? worker = await TryStartAsync(workers, log, connection, cancellationToken).ConfigureAwait(false);
        if (worker is null)
        {
            return await Task.Run(() => ImportRunner.RunAsync(connection, job, loc, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        var start = new ImportStart(TransferConnection.Of(connection), job);
        TransferStatus status = await RunAsync(worker, loc, ImportMethod, JsonSerializer.SerializeToElement(start, TransferJson.Options),
            json => progress?.Report(json.Deserialize<ImportProgress>(TransferJson.Options)!), cancellationToken).ConfigureAwait(false);
        return status.State switch
        {
            TransferState.Completed => status.Result!.Value.Deserialize<ImportOutcome>(TransferJson.Options)!.ToResult(),
            TransferState.Cancelled => throw new OperationCanceledException(cancellationToken),
            _ => throw new MongoTransferException(status.Error ?? loc["Xfer_WorkerExited"])
        };
    }

    private static async Task<IPluginWorkerClient?> TryStartAsync(IPluginWorkers workers, IPluginLogger log, MongoConnection connection,
        CancellationToken cancellationToken)
    {
        if (connection.Request is null)
        {
            return null;
        }
        try
        {
            return await workers.StartAsync(typeof(MongoTransferWorker).FullName!, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (InvalidOperationException ex)
        {
            // 每插件 worker 有上限:同时开着好几个导出导入时,多出来的那个在进程内跑,而不是失败。
            log.Info($"Transfer runs inside the host process: {ex.Message}");
            return null;
        }
    }

    private static async Task<TransferStatus> RunAsync(IPluginWorkerClient worker, Loc loc, string method, JsonElement start,
        Action<JsonElement> report, CancellationToken cancellationToken)
    {
        // 调用一律不带调用方的取消令牌:那会让宿主直接杀掉 worker,半截的 .part 文件就留在了磁盘上。
        // 取消改走 cancel 操作,与进程内的取消路径一致。
        TransferPoll poll = new(PollWaitMs);
        JsonElement pollPayload = JsonSerializer.SerializeToElement(poll, TransferJson.Options);
        long reported = 0;
        DateTime? cancelDeadline = null;
        try
        {
            _ = await worker.InvokeAsync(method, start, CancellationToken.None).ConfigureAwait(false);
            while (true)
            {
                if (cancelDeadline is null && cancellationToken.IsCancellationRequested)
                {
                    cancelDeadline = DateTime.UtcNow + CancelGrace;
                    _ = await worker.InvokeAsync(CancelMethod, null, CancellationToken.None).ConfigureAwait(false);
                }
                if (cancelDeadline is { } deadline && DateTime.UtcNow > deadline)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                JsonElement json = await worker.InvokeAsync(PollMethod, pollPayload, CancellationToken.None).ConfigureAwait(false);
                TransferStatus status = json.Deserialize<TransferStatus>(TransferJson.Options)!;
                if (status.Progress is { } progress && status.ProgressSequence != reported)
                {
                    reported = status.ProgressSequence;
                    report(progress);
                }
                if (status.State != TransferState.Running)
                {
                    return status;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !worker.IsRunning)
        {
            throw new MongoTransferException(loc["Xfer_WorkerExited"], ex);
        }
    }
}

/// <summary>worker 里的导出 / 导入失败(消息已是给人看的一句话)。</summary>
internal sealed class MongoTransferException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>worker 另开连接要的东西:改写过的请求(含口令)与解析好的设置。</summary>
internal sealed record TransferConnection(WorkspaceConnectRequest Request, MongoSettings Settings)
{
    public static TransferConnection Of(MongoConnection connection) =>
        new(connection.Request ?? throw new InvalidOperationException("The connection has no connect request."), connection.Settings);
}

internal sealed record ExportStart(TransferConnection Connection, ExportJob Job);

internal sealed record ImportStart(TransferConnection Connection, ImportJob Job);

internal sealed record TransferPoll(int WaitMs);

internal enum TransferState
{
    Running,
    Completed,
    Cancelled,
    Failed
}

internal sealed record TransferStatus(TransferState State, long ProgressSequence, JsonElement? Progress, JsonElement? Result, string? Error);

/// <summary><see cref="ImportResult" /> 过进程边界的样子:异常只带消息。</summary>
internal sealed record ImportOutcome(
    long Rows,
    long Inserted,
    long Updated,
    long Skipped,
    TimeSpan Elapsed,
    string? ErrorReport,
    string? BackupFile,
    bool Stopped,
    bool Cancelled,
    string? Failure)
{
    public static ImportOutcome From(ImportResult result) =>
        new(result.Rows, result.Inserted, result.Updated, result.Skipped, result.Elapsed, result.ErrorReport, result.BackupFile,
            result.Stopped, result.Cancelled, result.Failure?.Message);

    public ImportResult ToResult() =>
        new(Rows, Inserted, Updated, Skipped, Elapsed, ErrorReport, BackupFile, Stopped, Cancelled,
            Failure is null ? null : new MongoTransferException(Failure));
}

/// <summary>过进程边界的 JSON 约定:BSON 值按规范扩展 JSON 原样往返,不丢类型。</summary>
internal static class TransferJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        IgnoreReadOnlyProperties = true,
        Converters = { new BsonValueConverterFactory() }
    };

    private sealed class BsonValueConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeof(BsonValue).IsAssignableFrom(typeToConvert);

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(BsonValueConverter<>).MakeGenericType(typeToConvert))!;
    }

    private sealed class BsonValueConverter<T> : JsonConverter<T> where T : BsonValue
    {
        private static readonly JsonWriterSettings Canonical = new() { OutputMode = JsonOutputMode.CanonicalExtendedJson };

        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == System.Text.Json.JsonTokenType.Null ? null : (T)BsonDocument.Parse(reader.GetString())["v"];

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(new BsonDocument("v", value).ToJson(Canonical));
    }
}
