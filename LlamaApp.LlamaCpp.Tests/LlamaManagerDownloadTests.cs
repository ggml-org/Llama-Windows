using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Xunit;
using LlamaApp.Common;
using LlamaApp.Llama;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Unit tests for the download-event matching rules in
/// <see cref="LlamaManager"/>: SSE events must be matched to the download
/// that started them even though the server ids a model by its bare repo
/// while the download is in flight (the quant resolves only on completion),
/// while the download itself is started with the repo:quant form — and when
/// both ids pin a quant, the quants must agree so concurrent downloads of one
/// repo in different quants don't cross-terminate each other.
/// <para>Also covers the terminal-state classification the SSE-less download
/// fallback polls the model list with
/// (<c>LlamaManager.TryClassifyDownloadPoll</c>), the poll's one-step
/// decision (<c>LlamaManager.ClassifyDownloadPollStep</c>) and its one-shot
/// fetch (<c>LlamaManager.FetchModelsForPollAsync</c>) — a transient fetch
/// failure keeps the poll waiting (bounded by the failure cap), an absent
/// entry is terminal only after a prior listing or the never-listed window,
/// a failed fetch is never folded into an empty model list and only HTTP 200
/// speaks for the list at all, and a caller cancellation propagates as a
/// cancellation while the fetch's own budget expiring is just a failed fetch
/// — and the download-start POST's internal deadline, which must surface as
/// an explicit failure — never as a caller-visible cancellation.</para>
/// </summary>
public class LlamaManagerDownloadTests : IDisposable
{
    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var disposable in _disposables) disposable.Dispose();
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Exact_Id_Matches()
        => Assert.True(LlamaManager.SameDownloadModel(
            "ggml-org/gemma-3-4b-it-GGUF:Q4_0", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Exact_Id_Match_Is_Case_Insensitive()
        => Assert.True(LlamaManager.SameDownloadModel(
            "ggml-org/gemma-3-4b-it-GGUF:q4_0", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Bare_Repo_Event_Matches_RepoQuant_Download()
        => Assert.True(LlamaManager.SameDownloadModel(
            "ggml-org/gemma-3-4b-it-GGUF", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Broadcast_Event_Matches_Everything()
        => Assert.True(LlamaManager.SameDownloadModel(
            "*", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Another_Model_Does_Not_Match()
        => Assert.False(LlamaManager.SameDownloadModel(
            "ggml-org/gpt-oss-20b-GGUF:Q8_0", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Another_Repo_Does_Not_Match_Without_Quant()
        => Assert.False(LlamaManager.SameDownloadModel(
            "ggml-org/gpt-oss-20b-GGUF", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Same_Repo_Different_Quant_Does_Not_Match()
        => Assert.False(LlamaManager.SameDownloadModel(
            "ggml-org/gemma-3-4b-it-GGUF:Q8_0", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Same_Repo_Different_Quant_Does_Not_Match_Reversed()
        => Assert.False(LlamaManager.SameDownloadModel(
            "ggml-org/gemma-3-4b-it-GGUF:Q4_0", "ggml-org/gemma-3-4b-it-GGUF:Q8_0"));

    [Fact]
    public void Same_Repo_Same_Quant_Matches_Across_Casing()
        => Assert.True(LlamaManager.SameDownloadModel(
            "GGML-ORG/GEMMA-3-4B-IT-GGUF:q4_0", "ggml-org/gemma-3-4b-it-GGUF:Q4_0"));

    [Fact]
    public void Quantified_Event_Matches_Bare_Wanted_Id()
        => Assert.True(LlamaManager.SameDownloadModel(
            "ggml-org/gemma-3-4b-it-GGUF:Q4_0", "ggml-org/gemma-3-4b-it-GGUF"));

    [Fact]
    public void Poll_Listed_Downloading_Keeps_Waiting()
        => Assert.False(LlamaManager.TryClassifyDownloadPoll(Entry("downloading"), out _));

    [Fact]
    public void Poll_Listed_Not_Downloading_Is_Success()
    {
        Assert.True(LlamaManager.TryClassifyDownloadPoll(Entry("unloaded"), out var success));
        Assert.True(success);
    }

    [Fact]
    public void Poll_Listed_Incomplete_Is_Failure()
    {
        Assert.True(LlamaManager.TryClassifyDownloadPoll(Entry("incomplete"), out var success));
        Assert.False(success);
    }

    [Fact]
    public void Poll_Listed_Failed_Is_Failure()
    {
        Assert.True(LlamaManager.TryClassifyDownloadPoll(Entry("unloaded", failed: true), out var success));
        Assert.False(success);
    }

    [Fact]
    public void Poll_Absent_Never_Listed_Is_Failure()
    {
        Assert.True(LlamaManager.TryClassifyDownloadPoll(null, out var success));
        Assert.False(success);
    }

    // ---- Download poll step: one classification of one poll observation ----
    //
    // The contract the SSE-less download poll runs on: a FAILED fetch is a
    // transient condition (keep waiting, bounded by the failure cap — never
    // folded into "the model list is empty"), an absent entry is terminal only
    // once the model has been listed before or the never-listed window has
    // expired, and a listed entry defers to TryClassifyDownloadPoll.

    [Fact]
    public void Poll_Budgets_Are_Three_Fetch_Failures_And_A_Two_Minute_Never_Listed_Window()
    {
        Assert.Equal(3, LlamaManager.DownloadPollMaxFetchFailures);
        Assert.Equal(TimeSpan.FromSeconds(120), LlamaManager.DownloadPollNeverListedWindow);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void PollStep_Failed_Fetch_Below_The_Cap_Keeps_Waiting(int consecutiveFetchFailures)
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: false,
            entry: null,
            everListed: true,
            consecutiveFetchFailures,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.KeepWaiting, step);
        Assert.Null(message);
    }

    [Fact]
    public void PollStep_Failed_Fetch_At_The_Cap_Is_Lost_Contact()
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: false,
            entry: null,
            everListed: true,
            consecutiveFetchFailures: 3,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.Failed, step);
        Assert.Contains("Lost contact with the server", message);
    }

    [Fact]
    public void PollStep_Successful_Fetch_Absent_After_Listing_Is_Left_The_List()
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: true,
            entry: null,
            everListed: true,
            consecutiveFetchFailures: 0,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.Failed, step);
        Assert.Contains("left the server's model list", message);
    }

    [Fact]
    public void PollStep_Successful_Fetch_Absent_Before_Listing_Within_Window_Keeps_Waiting()
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: true,
            entry: null,
            everListed: false,
            consecutiveFetchFailures: 0,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.KeepWaiting, step);
        Assert.Null(message);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(300)]
    public void PollStep_Successful_Fetch_Absent_Before_Listing_After_Window_Is_Never_Appeared(int elapsedSeconds)
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: true,
            entry: null,
            everListed: false,
            consecutiveFetchFailures: 0,
            TimeSpan.FromSeconds(elapsedSeconds),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.Failed, step);
        Assert.Contains("never appeared", message);
    }

    [Fact]
    public void PollStep_Listed_Downloading_Keeps_Waiting()
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: true,
            entry: Entry("downloading"),
            everListed: true,
            consecutiveFetchFailures: 0,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.KeepWaiting, step);
        Assert.Null(message);
    }

    [Fact]
    public void PollStep_Listed_Unloaded_Is_Succeeded()
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: true,
            entry: Entry("unloaded"),
            everListed: true,
            consecutiveFetchFailures: 0,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.Succeeded, step);
        Assert.Null(message);
    }

    [Fact]
    public void PollStep_Listed_Incomplete_Is_Failed()
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: true,
            entry: Entry("incomplete"),
            everListed: true,
            consecutiveFetchFailures: 0,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.Failed, step);
        Assert.NotNull(message);
    }

    [Fact]
    public void PollStep_Listed_Failed_Is_Failed()
    {
        var step = LlamaManager.ClassifyDownloadPollStep(
            fetchSucceeded: true,
            entry: Entry("unloaded", failed: true),
            everListed: true,
            consecutiveFetchFailures: 0,
            TimeSpan.FromSeconds(30),
            out var message);

        Assert.Equal(LlamaManager.DownloadPollStep.Failed, step);
        Assert.NotNull(message);
    }

    // ---- FetchModelsForPollAsync: the poll's one-shot /models fetch ----
    //
    // The Ok flag is the whole point: a failed fetch (no request at all, any
    // status but exactly 200, an invalid body) must stay distinguishable from
    // a successful fetch of a genuinely empty model list — the fixed bug
    // folded the two together and read "no contact" as "nothing downloading".
    // The fetch's own budget expiring counts as a failed fetch; a caller
    // cancellation is the only thing that escapes as a throw.

    [Fact]
    public async Task Poll_Fetch_Without_Running_Server_Makes_No_Request()
    {
        var stub = new StubHandler(Response("{\"data\":[]}"));
        var manager = NewPollManager(stub);
        SetServerStatus(manager, LlamaManager.ServerState.Stopped);

        var fetch = await manager.FetchModelsForPollAsync(CancellationToken.None);

        Assert.False(fetch.Ok);
        Assert.Equal(0, stub.RequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task DownloadPreflight_DoesNotTreatAnUnavailableListingAsEmpty(HttpStatusCode status)
    {
        var manager = NewPollManager(new StubHandler(Response("""{"data":[]}""", status)));
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.GetModelsForDownloadAsync(CancellationToken.None));

        Assert.Contains("Try again", error.Message);
    }

    [Fact]
    public async Task Poll_Fetch_Server_Error_Is_Not_Ok()
    {
        var stub = new StubHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var manager = NewPollManager(stub);
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var fetch = await manager.FetchModelsForPollAsync(CancellationToken.None);

        Assert.False(fetch.Ok);
        Assert.Equal(1, stub.RequestCount);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"oops\":true}")]
    public async Task Poll_Fetch_Invalid_Body_Is_Not_Ok(string body)
    {
        // Malformed JSON and valid JSON without a `data` array are both "not a
        // models response" — neither may masquerade as an empty model list.
        var stub = new StubHandler(Response(body));
        var manager = NewPollManager(stub);
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var fetch = await manager.FetchModelsForPollAsync(CancellationToken.None);

        Assert.False(fetch.Ok);
    }

    [Fact]
    public async Task Poll_Fetch_Empty_Model_List_Is_Ok()
    {
        var stub = new StubHandler(Response("{\"data\":[]}"));
        var manager = NewPollManager(stub);
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var fetch = await manager.FetchModelsForPollAsync(CancellationToken.None);

        Assert.True(fetch.Ok);
        Assert.Empty(fetch.Models);
    }

    [Fact]
    public async Task Poll_Fetch_Valid_Model_List_Is_Ok_With_Model()
    {
        var stub = new StubHandler(Response("""
            {"data":[{"id":"ggml-org/gemma-3-4b-it-GGUF:Q4_0","status":{"value":"unloaded","failed":false}}]}
            """));
        var manager = NewPollManager(stub);
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var fetch = await manager.FetchModelsForPollAsync(CancellationToken.None);

        Assert.True(fetch.Ok);
        var model = Assert.Single(fetch.Models);
        Assert.Equal("ggml-org/gemma-3-4b-it-GGUF:Q4_0", model.Id);
        Assert.Equal("unloaded", model.Status);
        Assert.Equal("/models", stub.LastPath);
    }

    [Fact]
    public async Task Poll_Fetch_202_With_Empty_List_Is_Not_Ok()
    {
        // A 2xx is not automatically authoritative: 202 only says the request
        // was taken — its empty `data` must never be read as "the server
        // really has no models". Only HTTP 200 speaks for the list.
        var stub = new StubHandler(Response("{\"data\":[]}", HttpStatusCode.Accepted));
        var manager = NewPollManager(stub);
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var fetch = await manager.FetchModelsForPollAsync(CancellationToken.None);

        Assert.False(fetch.Ok);
        Assert.Equal(1, stub.RequestCount);
    }

    [Fact]
    public async Task Poll_Fetch_206_With_Valid_Body_Is_Not_Ok()
    {
        // 206 answers a range request with a fragment; even a perfectly
        // parseable body is not the whole model list the poll asked for.
        var stub = new StubHandler(Response("""
            {"data":[{"id":"ggml-org/gemma-3-4b-it-GGUF:Q4_0","status":{"value":"unloaded","failed":false}}]}
            """, HttpStatusCode.PartialContent));
        var manager = NewPollManager(stub);
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var fetch = await manager.FetchModelsForPollAsync(CancellationToken.None);

        Assert.False(fetch.Ok);
        Assert.Equal(1, stub.RequestCount);
    }

    // ---- Fetch budget vs caller cancellation (mirrors the POST's contract) ----

    [Fact]
    public async Task Poll_Fetch_Caller_Cancellation_Still_Throws()
    {
        // Caller cancellation must surface as a cancellation, never as
        // Ok=false. A pre-cancelled token makes that deterministic: no timer
        // races the fetch's own budget.
        var manager = NewPollManager(new StallUntilCanceledHandler());
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.FetchModelsForPollAsync(new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Poll_Fetch_Budget_Overload_Caller_Cancellation_Still_Throws()
    {
        // The budget overload carries the same contract: caller cancellation
        // propagates even with a generous budget still left.
        var manager = NewPollManager(new StallUntilCanceledHandler());
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.FetchModelsForPollAsync(
                TimeSpan.FromSeconds(5), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Poll_Fetch_Budget_Expiry_Is_A_Failed_Fetch_Not_A_Cancellation()
    {
        // The fetch's own budget expiring while the caller's token stays live
        // is one failed observation the poll retries — not an escaped
        // cancellation. The stalled handler never answers until its token
        // cancels it, so the budget is the only thing that can end the call.
        var manager = NewPollManager(new StallUntilCanceledHandler());
        SetServerStatus(manager, LlamaManager.ServerState.Running);

        var fetch = await manager.FetchModelsForPollAsync(
            TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.False(fetch.Ok);
    }

    // ---- Bounded download POST: internal deadline vs caller cancellation ----

    [Fact]
    public async Task Download_Post_Budget_Expiry_Is_A_Failure_Not_A_Cancellation()
    {
        using var client = Client(new StallUntilCanceledHandler());
        var reports = new Collector();

        // The internal budget expires while the caller's token stays live —
        // the outcome must be an explicit failure naming the timeout, not an
        // OperationCanceledException indistinguishable from a user cancel.
        var ok = await LlamaManager.TryPostDownloadAsync(
            client, "ggml-org/gemma-3-4b-it-GGUF:Q4_0",
            new StringContent("{}"), TimeSpan.FromMilliseconds(25),
            reports, CancellationToken.None);

        Assert.False(ok);
        var failure = Assert.Single(reports.Reports);
        Assert.True(failure.Failed);
        Assert.False(failure.Done);
        Assert.Contains("Timed out", failure.Message);
    }

    [Fact]
    public async Task Download_Post_Caller_Cancellation_Still_Throws()
    {
        using var client = Client(new StallUntilCanceledHandler());
        // An explicitly canceled caller token — deterministic caller
        // cancellation, no timer racing the internal budget (whose expiry must
        // never be mistaken for it).
        var cancel = new CancellationToken(canceled: true);
        var reports = new Collector();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LlamaManager.TryPostDownloadAsync(
                client, "ggml-org/gemma-3-4b-it-GGUF:Q4_0",
                new StringContent("{}"), TimeSpan.FromSeconds(5),
                reports, cancel));

        Assert.Empty(reports.Reports);
    }

    [Fact]
    public void Per_File_Events_Retain_Omitted_Files_And_Move_Aggregate_Forward()
    {
        var aggregate = new ModelDownloadProgressAccumulator();

        var first = Observe(aggregate, """
            {"progress":{
                "model.gguf":{"done":80,"total":100},
                "mmproj.gguf":{"done":20,"total":100}}}
            """);
        var modelOnly = Observe(aggregate, """
            {"progress":{"model.gguf":{"done":90,"total":100}}}
            """);
        var sidecarOnly = Observe(aggregate, """
            {"progress":{"mmproj.gguf":{"done":30,"total":100}}}
            """);

        Assert.Equal((100, 200), (first.DownloadedBytes, first.TotalBytes));
        Assert.Equal((110, 200), (modelOnly.DownloadedBytes, modelOnly.TotalBytes));
        Assert.Equal((120, 200), (sidecarOnly.DownloadedBytes, sidecarOnly.TotalBytes));
        Assert.True(first.Fraction < modelOnly.Fraction);
        Assert.True(modelOnly.Fraction < sidecarOnly.Fraction);
    }

    [Fact]
    public void Late_Sidecar_Discovery_Does_Not_Restart_The_Displayed_Fraction()
    {
        var aggregate = new ModelDownloadProgressAccumulator();
        var model = Observe(aggregate,
            "{\"progress\":{\"model.gguf\":{\"done\":80,\"total\":100}}}");

        var withSidecar = Observe(aggregate, """
            {"progress":{
                "model.gguf":{"done":80,"total":100},
                "drafter.gguf":{"done":0,"total":100}}}
            """);

        Assert.Equal(0.8, model.Fraction, precision: 6);
        Assert.Equal(80, withSidecar.DownloadedBytes); // raw bytes stay truthful
        Assert.Equal(200, withSidecar.TotalBytes);
        Assert.Equal(0.8, withSidecar.Fraction, precision: 6); // never 80% -> 40%
    }

    [Fact]
    public void Empty_And_Regressive_Snapshots_Do_Not_Erase_Known_Progress()
    {
        var aggregate = new ModelDownloadProgressAccumulator();
        var first = Observe(aggregate,
            "{\"progress\":{\"model.gguf\":{\"done\":50,\"total\":100}}}");
        var empty = Observe(aggregate, "{\"progress\":{}}");
        var regressive = Observe(aggregate,
            "{\"progress\":{\"model.gguf\":{\"done\":0,\"total\":0}}}");

        Assert.Equal(0.5, first.Fraction, precision: 6);
        Assert.Equal((50, 100), (empty.DownloadedBytes, empty.TotalBytes));
        Assert.Equal((50, 100), (regressive.DownloadedBytes, regressive.TotalBytes));
        Assert.Equal(first.Fraction, empty.Fraction);
        Assert.Equal(first.Fraction, regressive.Fraction);
    }

    [Fact]
    public void A_Deliberate_Retry_Uses_A_Fresh_Aggregate_And_Can_Reset()
    {
        var firstAttempt = new ModelDownloadProgressAccumulator();
        Assert.Equal(0.75, Observe(firstAttempt,
            "{\"progress\":{\"model.gguf\":{\"done\":75,\"total\":100}}}").Fraction);

        var retry = new ModelDownloadProgressAccumulator();
        var restarted = Observe(retry,
            "{\"progress\":{\"model.gguf\":{\"done\":0,\"total\":100}}}");

        Assert.Equal(0, restarted.DownloadedBytes);
        Assert.Equal(0, restarted.Fraction);
        Assert.False(restarted.Done);
        Assert.False(restarted.Failed);
    }

    [Theory]
    [InlineData("", "unloaded", true)]
    [InlineData("data: {broken\n\n", "incomplete", false)]
    [InlineData("data: {\"event\":\"download_finished\",\"model\":\"test/model:Q8_0\"}\n\n", "incomplete", false)]
    [InlineData("", "", false)]
    public async Task BrokenProgressStream_ReconcilesTheRequestedBuildWithoutReposting(
        string events, string status, bool expected)
    {
        var server = new DownloadHandler(events, status);
        var manager = NewPollManager(server);
        SetServerStatus(manager, LlamaManager.ServerState.Running);
        var model = new LlamaApp.HuggingFace.Repository
        {
            Name = "test/model", Quant = "Q4_0", License = "", Description = "", Parameters = "2B", Size = "1 GB"
        };
        var progress = new Collector();

        var success = await manager.DownloadModelAsync(model, progress);

        Assert.Equal(expected, success);
        Assert.Equal(1, server.Starts);
        var pending = Assert.Single(progress.Reports, p => !p.Done && !p.Failed);
        Assert.Equal(0, pending.TotalBytes);
        Assert.Contains("confirmation", pending.Message);
        var terminal = Assert.Single(progress.Reports, p => p.Done || p.Failed);
        Assert.Equal(expected, terminal.Done);
        Assert.Equal(!expected, terminal.Failed);
        Assert.Equal(model.ServerModelId, terminal.Model);
    }

    private sealed class DownloadHandler(string events, string status) : HttpMessageHandler
    {
        public int Starts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (request.RequestUri!.AbsolutePath == "/models/sse") return Task.FromResult(Response(events));
            if (request.Method == HttpMethod.Post)
            {
                Starts++;
                return Task.FromResult(Response("{}"));
            }
            return Task.FromResult(Response("""
                {"data":[{"id":"test/model:Q8_0","status":{"value":"loaded"}},
                         {"id":"test/model:Q4_0","status":{"value":"STATUS"}}]}
                """.Replace("STATUS", status)));
        }
    }

    private static LlamaManager.ServerModel Entry(string status, bool failed = false)
        => new() { Id = "ggml-org/gemma-3-4b-it-GGUF:Q4_0", Status = status, IsFailed = failed };

    private static ModelDownloadProgress Observe(
        ModelDownloadProgressAccumulator aggregate, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return aggregate.Observe("a/b", doc.RootElement);
    }

    /// <summary>Builds a manager whose private <c>_http</c> is the stub — the
    /// seam <see cref="LlamaManagerPresetRecoveryTests"/> uses: the original
    /// client is disposed before the replacement is installed, and the
    /// replacement is disposed (with the temp dir) in
    /// <see cref="Dispose"/>.</summary>
    private LlamaManager NewPollManager(HttpMessageHandler handler)
    {
        var dir = Path.Combine(Path.GetTempPath(), "llama-dlpoll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        var manager = new LlamaManager(2276, "127.0.0.1", null,
            new UserModelOverrides(Path.Combine(dir, UserModelOverrides.FileName)), dir,
            startSupervisor: false);
        var client = Client(handler);
        _disposables.Add(client);
        var httpField = typeof(LlamaManager).GetField("_http", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((HttpClient)httpField.GetValue(manager)!).Dispose();
        httpField.SetValue(manager, client);
        return manager;
    }

    private static void SetServerStatus(LlamaManager manager, LlamaManager.ServerState state)
        => typeof(LlamaManager).GetProperty(nameof(LlamaManager.ServerStatus))!
            .SetValue(manager, state);

    private static HttpResponseMessage Response(
        string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body) };

    /// <summary>Answers every request with one canned response, counting the
    /// requests and remembering the last path so a test can prove a request
    /// did or did not happen.</summary>
    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? LastPath { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastPath = request.RequestUri?.AbsolutePath;
            return Task.FromResult(response);
        }
    }

    private static HttpClient Client(HttpMessageHandler handler) => new(handler)
    {
        BaseAddress = new Uri("http://127.0.0.1:9932"),
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>A handler that never answers until its token cancels it.</summary>
    private sealed class StallUntilCanceledHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable");
        }
    }

    /// <summary>Records reports synchronously (Progress&lt;T&gt; would post them
    /// to the thread pool and race the assertions).</summary>
    private sealed class Collector : IProgress<ModelDownloadProgress>
    {
        public List<ModelDownloadProgress> Reports { get; } = new();
        public void Report(ModelDownloadProgress value) => Reports.Add(value);
    }
}
