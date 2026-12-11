using System.Text;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Plugin.Mongo.Bson;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.Plugin.Mongo.Transfer;
using VelaShell.Plugin.Mongo.Ui;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// 导出 / 导入经后台 worker 跑:作业与结果过一次 JSON 文本(模拟进程间管道)之后结果与进程内一致,
/// 取消走 worker 自己的取消路径,worker 意外退出与起不来时的表现。
/// 写服务器的测试只碰自己建的 <c>velashell_transfer_*</c> 库,收尾 drop 掉。
/// </summary>
[TestClass]
public sealed class TransferWorkerTests
{
    [TestMethod]
    public void Jobs_round_trip_with_bson_types_intact()
    {
        var info = new CollectionInfo("db", "orders", CollectionKind.Collection,
            new BsonDocument("validator", new BsonDocument("total", new BsonDocument("$type", "decimal"))));
        var job = new ExportJob
        {
            Database = "db",
            Sources = [new ExportSource(info, [new("total", "金额", CellConversion.Fixed2)])],
            Format = ExportFormat.Csv,
            Target = "orders.csv",
            Filter = new BsonDocument
            {
                { "total", new BsonDocument("$gt", new BsonDecimal128(Decimal128.Parse("1.50"))) },
                { "at", new BsonDateTime(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)) },
                { "_id", ObjectId.Parse("665f1c2a9d3e4b0012345678") },
                { "n", 7L }
            },
            Csv = new CsvOptions { Delimiter = ';' }
        };
        ExportJob back = RoundTrip(job);
        Assert.AreEqual(job.Filter, back.Filter);
        Assert.AreEqual(BsonType.Int64, back.Filter["n"].BsonType);
        Assert.AreEqual(BsonType.Decimal128, back.Filter["total"]["$gt"].BsonType);
        Assert.AreEqual(info, back.Sources[0].Info);
        Assert.AreEqual(';', back.Csv.Delimiter);
        Assert.AreEqual(CellConversion.Fixed2, back.Sources[0].Columns![0].Conversion);

        var rules = new ImportRules
        {
            Enums = new Dictionary<string, BsonArray> { ["status"] = ["paid", "pending"] },
            Validator = new BsonDocument("$jsonSchema", new BsonDocument("required", new BsonArray { "n" })),
            Mode = ImportWriteMode.Upsert,
            MatchKey = "n"
        };
        ImportRules rulesBack = RoundTrip(rules);
        Assert.AreEqual(rules.Validator, rulesBack.Validator);
        Assert.AreEqual(rules.Enums["status"], rulesBack.Enums["status"]);
        Assert.AreEqual(ImportWriteMode.Upsert, rulesBack.Mode);
    }

    [TestMethod]
    public async Task Export_and_import_run_in_the_worker_with_the_same_results()
    {
        await TestServer.RequireAsync();
        await using MongoConnection connection = await TestServer.OpenAsync();
        string db = $"velashell_transfer_{Guid.NewGuid():N}"[..28];
        string dir = ExportTests.TempDir();
        var workers = new InProcessWorkers();
        var log = new CollectingLogger();
        try
        {
            IMongoCollection<BsonDocument> orders = connection.Collection(db, "orders");
            await orders.InsertManyAsync(Enumerable.Range(1, 1200).Select(static i => new BsonDocument
            {
                { "orderNo", $"SO-{i:00000}" },
                { "total", new BsonDecimal128(Decimal128.Parse($"{i}.5")) },
                { "status", i % 2 == 0 ? "paid" : "pending" }
            }));
            CollectionInfo info = (await connection.ListCollectionsAsync(db)).Single(static c => c.Name == "orders");
            string csv = Path.Combine(dir, "orders.csv");
            var progress = new List<ExportProgress>();
            ExportResult exported = await MongoTransfer.ExportAsync(workers, log, new Loc("en"), connection, new ExportJob
            {
                Database = db,
                Sources = [new ExportSource(info, [new("orderNo", "No", CellConversion.None), new("total", "Total", CellConversion.Fixed2)])],
                Format = ExportFormat.Csv,
                Target = csv,
                Filter = new BsonDocument("status", "paid"),
                Sort = new BsonDocument("orderNo", 1)
            }, new SyncProgress<ExportProgress>(progress.Add), CancellationToken.None);

            Assert.AreEqual(1, workers.Started, "the export ran in a worker");
            Assert.IsTrue(workers.Clients.All(static c => c.Disposed), "the worker is released when the job ends");
            Assert.AreEqual(600, exported.Documents);
            Assert.AreSequenceEqual([csv], exported.Files);
            Assert.AreEqual(600, progress[^1].Documents);
            string[] lines = await File.ReadAllLinesAsync(csv, Encoding.UTF8);
            Assert.AreEqual("No,Total", lines[0].TrimStart('\uFEFF'));
            Assert.AreEqual("SO-00002,2.50", lines[1]);
            Assert.HasCount(601, lines);

            // 导出的 CSV 再经 worker 导回另一集合:第 3 行改坏,出错即停 —— 前两行落盘、错误报告交回主进程。
            lines[3] = "SO-BAD,abc";
            await File.WriteAllLinesAsync(csv, lines, new UTF8Encoding(true));
            ImportColumn[] columns =
            [
                new() { Source = "No", Index = 0, Target = "orderNo", Kind = BsonKind.String },
                new() { Source = "Total", Index = 1, Target = "total", Kind = BsonKind.Decimal128 }
            ];
            ImportResult imported = await MongoTransfer.ImportAsync(workers, log, new Loc("en"), connection, new ImportJob
            {
                Database = db,
                Collection = "copy",
                Source = ImportSource.Sniff(csv),
                Columns = columns,
                Rules = new ImportRules(),
                StopOnError = true,
                ReportDirectory = dir
            }, null, CancellationToken.None);

            Assert.AreEqual(2, workers.Started);
            Assert.IsTrue(imported.Stopped);
            Assert.IsNull(imported.Failure);
            Assert.AreEqual(2, imported.Inserted);
            Assert.AreEqual(1, imported.Skipped);
            Assert.IsNotNull(imported.ErrorReport);
            Assert.IsTrue(File.Exists(imported.ErrorReport));
            BsonDocument first = await connection.Collection(db, "copy").Find(new BsonDocument("orderNo", "SO-00002")).FirstAsync();
            Assert.AreEqual(BsonType.Decimal128, first["total"].BsonType);
        }
        finally
        {
            await connection.Client.DropDatabaseAsync(db);
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task Cancelling_goes_through_the_worker_and_leaves_no_partial_file()
    {
        await TestServer.RequireAsync();
        await using MongoConnection connection = await TestServer.OpenAsync();
        string db = $"velashell_transfer_{Guid.NewGuid():N}"[..28];
        string dir = ExportTests.TempDir();
        using var cts = new CancellationTokenSource();
        // 作业一交出去就取消:worker 还在连服务器,取消要经 cancel 操作送达,而不是让宿主杀进程。
        var workers = new InProcessWorkers(method =>
        {
            if (method == MongoTransfer.ExportMethod)
            {
                cts.Cancel();
            }
        });
        try
        {
            await connection.Collection(db, "orders").InsertOneAsync(new BsonDocument("n", 1));
            CollectionInfo info = (await connection.ListCollectionsAsync(db)).Single(static c => c.Name == "orders");
            string target = Path.Combine(dir, "orders.json");
            _ = await Assert.ThrowsAsync<OperationCanceledException>(() => MongoTransfer.ExportAsync(workers, new CollectingLogger(), new Loc("en"),
                connection, new ExportJob { Database = db, Sources = [new ExportSource(info)], Format = ExportFormat.Json, Target = target },
                null, cts.Token));
            Assert.Contains(MongoTransfer.CancelMethod, workers.Clients.Single().Methods);
            Assert.IsTrue(workers.Clients.Single().Disposed);
            Assert.IsFalse(File.Exists(target));
            Assert.IsFalse(File.Exists(target + ".part"));
        }
        finally
        {
            await connection.Client.DropDatabaseAsync(db);
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task A_worker_that_exits_fails_the_job_with_a_readable_reason()
    {
        await TestServer.RequireAsync();
        await using MongoConnection connection = await TestServer.OpenAsync();
        string dir = ExportTests.TempDir();
        var workers = new InProcessWorkers(method =>
        {
            if (method == MongoTransfer.PollMethod)
            {
                throw new IOException("pipe closed");
            }
        }, exitOnFailure: true);
        try
        {
            var info = new CollectionInfo("db", "orders", CollectionKind.Collection, []);
            var loc = new Loc("en");
            MongoTransferException error = await Assert.ThrowsAsync<MongoTransferException>(() => MongoTransfer.ExportAsync(workers,
                new CollectingLogger(), loc, connection,
                new ExportJob { Database = "db", Sources = [new ExportSource(info)], Format = ExportFormat.Json, Target = Path.Combine(dir, "x.json") },
                null, CancellationToken.None));
            Assert.AreEqual(loc["Xfer_WorkerExited"], error.Message);
            _ = Assert.IsInstanceOfType<IOException>(error.InnerException);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task Without_a_worker_the_export_runs_in_process()
    {
        await TestServer.RequireAsync();
        await using MongoConnection connection = await TestServer.OpenAsync();
        string db = $"velashell_transfer_{Guid.NewGuid():N}"[..28];
        string dir = ExportTests.TempDir();
        try
        {
            await connection.Collection(db, "orders").InsertOneAsync(new BsonDocument("n", 1));
            CollectionInfo info = (await connection.ListCollectionsAsync(db)).Single(static c => c.Name == "orders");
            var log = new CollectingLogger();
            foreach (IPluginWorkers workers in (IPluginWorkers[])[UnsupportedPluginWorkers.Instance, new FullWorkers()])
            {
                string target = Path.Combine(dir, $"orders-{Guid.NewGuid():N}.json");
                ExportResult result = await MongoTransfer.ExportAsync(workers, log, new Loc("en"), connection,
                    new ExportJob { Database = db, Sources = [new ExportSource(info)], Format = ExportFormat.Json, Target = target },
                    null, CancellationToken.None);
                Assert.AreEqual(1, result.Documents);
                Assert.IsTrue(File.Exists(target));
            }
        }
        finally
        {
            await connection.Client.DropDatabaseAsync(db);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static T RoundTrip<T>(T value)
    {
        string json = JsonSerializer.Serialize(value, TransferJson.Options);
        return JsonSerializer.Deserialize<T>(json, TransferJson.Options)!;
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>已到每插件 worker 上限的宿主。</summary>
    private sealed class FullWorkers : IPluginWorkers
    {
        public Task<IPluginWorkerClient> StartAsync(string entryType, CancellationToken cancellationToken = default) =>
            Task.FromException<IPluginWorkerClient>(new InvalidOperationException("A plugin can own at most 4 running workers."));
    }

    /// <summary>
    /// 在测试进程里扮演宿主:按类型名实例化 worker,每次调用的载荷与结果都过一遍 JSON 文本,
    /// 与真实宿主经命名管道传 JSON 一样不共享任何对象。
    /// </summary>
    private sealed class InProcessWorkers(Action<string>? onInvoke = null, bool exitOnFailure = false) : IPluginWorkers
    {
        public int Started { get; private set; }

        public List<Client> Clients { get; } = [];

        public async Task<IPluginWorkerClient> StartAsync(string entryType, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Type type = typeof(MongoTransferWorker).Assembly.GetType(entryType, throwOnError: true)!;
            var worker = (IPluginWorker)Activator.CreateInstance(type)!;
            var context = new TestPluginContext();
            await worker.ActivateAsync(context, cancellationToken);
            Started++;
            var client = new Client(worker, context, onInvoke, exitOnFailure);
            Clients.Add(client);
            return client;
        }
    }

    private sealed class Client(IPluginWorker worker, TestPluginContext context, Action<string>? onInvoke, bool exitOnFailure) : IPluginWorkerClient
    {
        public List<string> Methods { get; } = [];

        public bool Disposed { get; private set; }

        public int ProcessId => Environment.ProcessId;

        public bool IsRunning { get => !Disposed && !field; private set; }

        public async Task<JsonElement> InvokeAsync(string method, JsonElement? payload = null, CancellationToken cancellationToken = default)
        {
            Methods.Add(method);
            try
            {
                onInvoke?.Invoke(method);
            }
            catch when (exitOnFailure)
            {
                IsRunning = true;
                throw;
            }
            JsonElement? sent = payload is { } json ? JsonElement.Parse(json.GetRawText()) : null;
            JsonElement result = await worker.InvokeAsync(method, sent, cancellationToken);
            return JsonElement.Parse(result.GetRawText());
        }

        public async ValueTask DisposeAsync()
        {
            if (!Disposed)
            {
                Disposed = true;
                await worker.DeactivateAsync(CancellationToken.None);
                context.Dispose();
            }
        }
    }
}
