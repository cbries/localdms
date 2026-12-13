using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Dms.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dms.IntegrationTests;

public sealed class JobQueueTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EnqueueDeduplicatesActiveJobsAndKeepsHighestPriority()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var queue = host.Get<JobQueue>();
        var source = await InboxIdAsync(host);

        var first = await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: source, Priority: JobPriority.Background), Ct);
        var second = await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: source, Priority: JobPriority.Manual), Ct);
        Assert.Equal(first, second);
        Assert.Equal(JobPriority.Manual, (await JobAsync(host, first)).Priority);

        // Auch ein laufender Job verhindert Duplikate …
        var claimed = await queue.ClaimAsync(JobLane.Io, "w1", Ct);
        Assert.Equal(first, claimed!.Id);
        Assert.Equal(first, await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: source), Ct));

        // … ein abgeschlossener nicht mehr.
        await queue.CompleteAsync(first, "w1", 5, Ct);
        var next = await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: source), Ct);
        Assert.NotEqual(first, next);
        Assert.Equal(JobStatus.Succeeded, (await JobAsync(host, first)).Status);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("fail")]
    [InlineData("recover")]
    [InlineData("defer")]
    public async Task ReprocessingRequestedDuringRunningJobIsNotLost(string outcome)
    {
        await using var host = await TestHost.StartAsync(postgres);
        var queue = host.Get<JobQueue>();
        var document = (await host.UploadAsync("rechnung.txt", SampleDocuments.Invoice)).DocumentId!.Value;
        var id = await queue.EnqueueAsync(new EnqueueRequest(JobType.Classify, document), Ct);
        var running = await queue.ClaimAsync(JobLane.Ai, "w1", Ct);
        Assert.Equal(id, running!.Id);
        await queue.EnqueueAsync(new EnqueueRequest(JobType.Classify, document, Payload: new JobPayload { Force = true }, RepeatAfterRunning: true), Ct);
        await queue.EnqueueAsync(new EnqueueRequest(JobType.Classify, document, Payload: new JobPayload { Force = true }, RepeatAfterRunning: true), Ct);

        switch (outcome)
        {
            case "complete":
                await queue.CompleteAsync(id, "w1", 1, Ct);
                break;
            case "fail":
                Assert.True(await queue.FailAsync(running, "w1", "Fehler", permanent: true, 1, Ct));
                break;
            case "recover":
                await host.ExecuteAsync("UPDATE processing_jobs SET attempts = max_attempts, lease_expires_at = now() - interval '1 minute' WHERE id = @id", ("id", id));
                Assert.Equal(1, await queue.RecoverExpiredLeasesAsync(ct: Ct));
                await host.MakeDelayedJobsDueAsync();
                break;
            case "defer":
                await queue.DeferAsync(id, "w1", TimeSpan.Zero, "Später", Ct);
                break;
        }

        var next = await queue.ClaimAsync(JobLane.Ai, "w2", Ct);
        Assert.NotNull(next);
        Assert.Equal(id, next.Id);
        Assert.True(JobPayload.Parse(next.Payload).Force);
        await queue.CompleteAsync(id, "w2", 1, Ct);
        Assert.Null(await queue.ClaimAsync(JobLane.Ai, "w3", Ct));
        Assert.Equal(JobStatus.Succeeded, (await JobAsync(host, id)).Status);
    }

    [Fact]
    public async Task ClaimsFollowPriorityAndParallelWorkersGetEachJobExactlyOnce()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var queue = host.Get<JobQueue>();
        await queue.EnqueueManyAsync(Enumerable.Range(0, 40)
            .Select(i => new EnqueueRequest(JobType.Thumbnail, Priority: i == 17 ? JobPriority.Upload : JobPriority.NewFile, DedupKey: $"it:{i}"))
            .ToList(), Ct);

        var claimed = new System.Collections.Concurrent.ConcurrentBag<ProcessingJob>();
        var first = await queue.ClaimAsync(JobLane.Io, "w-first", Ct);
        Assert.Equal("it:17", first!.DedupKey);
        claimed.Add(first);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            while (await queue.ClaimAsync(JobLane.Io, $"w{worker}", Ct) is { } job)
            {
                claimed.Add(job);
                await queue.CompleteAsync(job.Id, $"w{worker}", 1, Ct);
            }
        }, Ct)));

        Assert.Equal(40, claimed.Count);
        Assert.Equal(40, claimed.Select(j => j.Id).Distinct().Count());
        Assert.All(claimed, j => Assert.Equal(1, j.Attempts));
        Assert.Null(await queue.ClaimAsync(JobLane.Io, "w-last", Ct));
    }

    [Fact]
    public async Task TransientFailuresAreRetriedWithBackoffUntilMaxAttempts()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var queue = host.Get<JobQueue>();
        var handler = new ScriptedHandler(_ => throw new InvalidOperationException("Datenträger kurz nicht erreichbar"));
        var executor = Executor(host, handler);
        var id = await queue.EnqueueAsync(new EnqueueRequest(JobType.Thumbnail, DedupKey: "it:retry"), Ct);

        Assert.Equal(JobOutcome.Retrying, await RunNextAsync(queue, executor));
        var job = await JobAsync(host, id);
        Assert.Equal((JobStatus.Pending, 1), (job.Status, job.Attempts));
        Assert.Equal("Datenträger kurz nicht erreichbar", job.LastError);
        Assert.InRange(job.AvailableAt - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(31));
        Assert.Null(await queue.ClaimAsync(JobLane.Io, "it", Ct)); // Backoff: noch nicht fällig

        await host.MakeDelayedJobsDueAsync();
        Assert.Equal(JobOutcome.Retrying, await RunNextAsync(queue, executor));
        Assert.InRange((await JobAsync(host, id)).AvailableAt - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(121));

        await host.MakeDelayedJobsDueAsync();
        Assert.Equal(JobOutcome.Failed, await RunNextAsync(queue, executor));
        job = await JobAsync(host, id);
        Assert.Equal((JobStatus.Failed, 3), (job.Status, job.Attempts));
        Assert.Equal(1, handler.FailedCalls);

        // Manuelles „Erneut versuchen“ setzt die Versuche zurück.
        Assert.Equal(1, await queue.RetryAsync(id, Ct));
        handler.Behavior = _ => Task.CompletedTask;
        Assert.Equal(JobOutcome.Succeeded, await RunNextAsync(queue, executor));
        job = await JobAsync(host, id);
        Assert.Equal((JobStatus.Succeeded, 1), (job.Status, job.Attempts));
    }

    [Fact]
    public async Task PermanentErrorsFailImmediatelyAndDeferralsDoNotCountAsAttempts()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var queue = host.Get<JobQueue>();
        var handler = new ScriptedHandler(_ => throw new DeferJobException(TimeSpan.FromMinutes(2), "Ollama ist nicht erreichbar"));
        var executor = Executor(host, handler);
        var id = await queue.EnqueueAsync(new EnqueueRequest(JobType.Thumbnail, DedupKey: "it:defer"), Ct);

        Assert.Equal(JobOutcome.Deferred, await RunNextAsync(queue, executor));
        var job = await JobAsync(host, id);
        Assert.Equal((JobStatus.Pending, 0), (job.Status, job.Attempts));
        Assert.True(job.AvailableAt > DateTimeOffset.UtcNow.AddSeconds(90));

        await host.MakeDelayedJobsDueAsync();
        handler.Behavior = _ => throw new PermanentJobException("Datei ist beschädigt");
        Assert.Equal(JobOutcome.Failed, await RunNextAsync(queue, executor));
        job = await JobAsync(host, id);
        Assert.Equal((JobStatus.Failed, 1), (job.Status, job.Attempts));
        Assert.Equal("Datei ist beschädigt", job.LastError);
        Assert.Equal(1, handler.FailedCalls);
    }

    [Fact]
    public async Task ExpiredLeasesAndJobsOfDeadWorkersAreRecovered()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var queue = host.Get<JobQueue>();
        var expired = await queue.EnqueueAsync(new EnqueueRequest(JobType.Thumbnail, DedupKey: "it:expired"), Ct);
        await queue.ClaimAsync(JobLane.Io, "worker-a:1", Ct);
        await host.ExecuteAsync("UPDATE processing_jobs SET lease_expires_at = now() - interval '1 minute' WHERE id = @id", ("id", expired));

        var previous = await queue.EnqueueAsync(new EnqueueRequest(JobType.Thumbnail, DedupKey: "it:dead-worker"), Ct);
        await queue.ClaimAsync(JobLane.Io, "worker-b:old", Ct);

        // Ein Dokument, dessen Job bereits alle Versuche verbraucht hat, wird als fehlgeschlagen markiert.
        var document = (await host.UploadAsync("brief.txt", "Ein Brief an die Hausverwaltung wegen der Heizung.")).DocumentId!.Value;
        var extract = await queue.ClaimAsync(JobLane.Ocr, "worker-a:1", Ct);
        Assert.Equal(document, extract!.DocumentId);
        await host.ExecuteAsync("UPDATE processing_jobs SET attempts = max_attempts, lease_expires_at = now() - interval '1 minute' WHERE id = @id", ("id", extract.Id));

        Assert.Equal(3, await queue.RecoverExpiredLeasesAsync("worker-b:", "worker-b:new", Ct));

        Assert.Equal(JobStatus.Pending, (await JobAsync(host, expired)).Status);
        Assert.Equal(JobStatus.Pending, (await JobAsync(host, previous)).Status);
        Assert.Null((await JobAsync(host, previous)).LockedBy);
        Assert.Equal(JobStatus.Failed, (await JobAsync(host, extract.Id)).Status);
        await using var db = await host.DbAsync();
        Assert.Equal(DocumentStatus.Failed, (await db.Documents.SingleAsync(d => d.Id == document, Ct)).Status);

        // Freigegebene Jobs werden nach kurzer Wartezeit erneut vergeben.
        await host.MakeDelayedJobsDueAsync();
        var again = await queue.ClaimAsync(JobLane.Io, "worker-b:new", Ct);
        Assert.Equal(2, again!.Attempts);
    }

    private static async Task<Guid> InboxIdAsync(TestHost host)
    {
        await using var db = await host.DbAsync();
        return (await db.Sources.SingleAsync(s => s.Name == DbInitializer.InboxSourceName, Ct)).Id;
    }

    private static async Task<ProcessingJob> JobAsync(TestHost host, long id)
    {
        await using var db = await host.DbAsync();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, Ct);
    }

    private static JobExecutor Executor(TestHost host, IJobHandler handler) =>
        new([handler], host.Get<JobQueue>(), host.Get<SettingsService>(), NullLogger<JobExecutor>.Instance);

    private static async Task<JobOutcome> RunNextAsync(JobQueue queue, JobExecutor executor)
    {
        var job = await queue.ClaimAsync(JobLane.Io, "it", Ct);
        Assert.NotNull(job);
        return await executor.ExecuteAsync(job, "it", Ct);
    }

    private sealed class ScriptedHandler(Func<JobExecutionContext, Task> behavior) : IJobHandler
    {
        public Func<JobExecutionContext, Task> Behavior { get; set; } = behavior;
        public int FailedCalls { get; private set; }
        public JobType Type => JobType.Thumbnail;

        public Task HandleAsync(JobExecutionContext context, CancellationToken ct) => Behavior(context);

        public Task OnFailedAsync(JobExecutionContext context, string error, CancellationToken ct)
        {
            FailedCalls++;
            return Task.CompletedTask;
        }
    }
}
