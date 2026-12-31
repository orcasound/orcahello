using Microsoft.JSInterop;
using AIForOrcas.Client.BL.Services;
using AIForOrcas.Client.Web.Services;
using AIForOrcas.Client.Web.Pages.Detections;
using AIForOrcas.DTO;
using AIForOrcas.DTO.API;
using PageResult = AIForOrcas.DTO.PaginatedResponseDTO<System.Collections.Generic.List<AIForOrcas.DTO.API.Detection>>;

namespace AIForOrcas.Client.Web.Tests.Unit;

[TestClass]
public class DetectionLoadTests
{
    // Record player cleanup without a browser or audio.
    private sealed class Player : IJSRuntime
    {
        public int Stops { get; private set; }
        public TaskCompletionSource PendingStop { get; set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object[] args) =>
            InvokeAsync<T>(identifier, CancellationToken.None, args);

        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object[] args)
        {
            Assert.AreEqual("DestroyActivePlayer", identifier);
            Stops++;
            if (PendingStop != null)
            {
                await PendingStop.Task;
            }
            return default;
        }
    }

    // Hold the write open independently of list requests.
    private sealed class SaveService : IDetectionService
    {
        public TaskCompletionSource Saved { get; } = new();
        public Task UpdateRequestAsync(DetectionUpdate request) => Saved.Task;
        public Task<Detection> GetDetectionAsync(string id) => throw new NotSupportedException();
        public Task<PageResult> GetDetectionsAsync(PaginationOptionsDTO p, IFilterOptions f) => throw new NotSupportedException();
        public Task<PageResult> GetCandidateDetectionsAsync(PaginationOptionsDTO p, IFilterOptions f) => throw new NotSupportedException();
        public Task<PageResult> GetConfirmedDetectionsAsync(PaginationOptionsDTO p, IFilterOptions f) => throw new NotSupportedException();
        public Task<PageResult> GetUnconfirmedDetectionsAsync(PaginationOptionsDTO p, IFilterOptions f) => throw new NotSupportedException();
        public Task<PageResult> GetFalseDetectionsAsync(PaginationOptionsDTO p, IFilterOptions f) => throw new NotSupportedException();
    }

    // Supply each response explicitly so the order never depends on network timing.
    private sealed class TestPage : Candidates
    {
        public TestPage()
        {
            JSRuntime = new Player();
            Service = new SaveService();
            TagCache = new UserTagCache();
        }

        public void ChangeFilter() => filterOptions = new CandidateFilterOptionsDTO { Timeframe = "24h" };
        public Task Submit() => ActOnSubmitCallback(new DetectionUpdate { Id = "first", Tags = "call" });
        public void FinishSave() => ((SaveService)Service).Saved.SetResult();
        public int Stops => ((Player)JSRuntime).Stops;
        public TaskCompletionSource DelayStop() => ((Player)JSRuntime).PendingStop = new TaskCompletionSource();
        public string Scroll { get => _scrollToDetectionId; set => _scrollToDetectionId = value; }
        public Task Select(bool filter) => filter
            ? ActOnApplyFilterCallback(new CandidateFilterOptionsDTO())
            : ActOnSelectPageCallback(new PaginationOptionsDTO { Page = 2 });

        public Queue<Task<PageResult>> Responses { get; } = new();
        public List<int> Requests { get; } = new();
        public string Status => loadStatus;
        public string Card => detectionMinutes?.SingleOrDefault()?.Id;
        public PaginationResultsDTO Results => pagination;

        // Use the same options object across loads, as the filter callback does.
        public Task Load(int page)
        {
            paginationOptions.Page = page;
            return LoadDetections();
        }

        // Record the page number before the shared options can change.
        protected override Task<PageResult> FetchDetectionsAsync(PaginationOptionsDTO options, CandidateFilterOptionsDTO filter)
        {
            Requests.Add(options.Page);
            return Responses.Dequeue();
        }
    }

    // Use distinct counts to check all three header values.
    private static PageResult Result(string id, int pages) => new()
    {
        Response = new List<Detection> { new Detection { Id = id } },
        TotalAmountPages = pages,
        TotalNumberRecords = pages * 10,
        TotalNumberMinutes = pages * 5
    };

    // The newer request must keep its cards, status and page counts.
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OlderResponseCannotReplaceNewerPage(bool failed)
    {
        var page = new TestPage();
        var slow = new TaskCompletionSource<PageResult>();
        page.Responses.Enqueue(slow.Task);
        page.Responses.Enqueue(Task.FromResult(Result("new", 4)));

        var older = page.Load(1);
        await page.Load(2);
        slow.SetResult(failed ? new PageResult() : Result("old", 3));
        await older;

        Assert.AreEqual("new", page.Card);
        Assert.IsNull(page.Status);
        Assert.AreEqual(2, page.Results.CurrentPage);
        Assert.AreEqual(4, page.Results.TotalNumberOfPages);
        Assert.AreEqual(40, page.Results.TotalNumberOfRecords);
        Assert.AreEqual(20, page.Results.TotalNumberOfMinutes);
    }

    // An obsolete page count must not redirect the newer load to a different page.
    [TestMethod]
    public async Task OlderResponseCannotClampNewerPage()
    {
        var page = new TestPage();
        var slow = new TaskCompletionSource<PageResult>();
        page.Responses.Enqueue(slow.Task);
        page.Responses.Enqueue(Task.FromResult(Result("new", 5)));
        page.Responses.Enqueue(Task.FromResult(Result("unwanted", 1)));

        var older = page.Load(1);
        await page.Load(4);
        slow.SetResult(Result("old", 1));
        await older;

        CollectionAssert.AreEqual(new[] { 1, 4 }, page.Requests);
        Assert.AreEqual(4, page.Results.CurrentPage);
    }

    // A valid last-page retry can itself become stale while waiting for data.
    [TestMethod]
    [Timeout(10000)]
    public async Task OlderRetryCannotReplaceNewerPage()
    {
        var page = new TestPage();
        var retry = new TaskCompletionSource<PageResult>();
        page.Responses.Enqueue(Task.FromResult(Result("gone", 2)));
        page.Responses.Enqueue(retry.Task);
        page.Responses.Enqueue(Task.FromResult(Result("new", 6)));

        var older = page.Load(3);
        await page.Load(1);
        retry.SetResult(Result("old", 2));
        await older;

        CollectionAssert.AreEqual(new[] { 3, 2, 1 }, page.Requests);
        Assert.AreEqual("new", page.Card);
        Assert.AreEqual(6, page.Results.TotalNumberOfPages);
    }

    // A newer failure must remain visible even if the older request succeeds.
    [TestMethod]
    public async Task OlderSuccessCannotHideNewerFailure()
    {
        var page = new TestPage();
        var slow = new TaskCompletionSource<PageResult>();
        page.Responses.Enqueue(slow.Task);
        page.Responses.Enqueue(Task.FromResult(new PageResult()));

        var older = page.Load(1);
        await page.Load(1);
        slow.SetResult(Result("old", 2));
        await older;

        Assert.IsNotNull(page.Status);
        Assert.IsNull(page.Card);
        Assert.AreEqual(0, page.Results.TotalNumberOfRecords);
    }

    // A submit can start its own reload before a page or filter request finishes.
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SelectionStopsPlayerEvenWhenSuperseded(bool filter)
    {
        var page = new TestPage { Scroll = "previous" };
        var slow = new TaskCompletionSource<PageResult>();
        page.Responses.Enqueue(slow.Task);
        page.Responses.Enqueue(Task.FromResult(Result("latest", 3)));

        var selection = page.Select(filter);
        Assert.AreEqual(1, page.Stops);
        Assert.IsNull(page.Scroll);
        await page.Load(1);
        slow.SetResult(Result("late", 2));
        await selection;

        Assert.AreEqual("latest", page.Card);
        Assert.AreEqual(1, page.Stops);
    }

    // Leaving a page invalidates a response still in flight.
    [TestMethod]
    public async Task LateResponseCannotPopulateDisposedPage()
    {
        var page = new TestPage();
        var slow = new TaskCompletionSource<PageResult>();
        page.Responses.Enqueue(slow.Task);

        var load = page.Load(1);
        page.Dispose();
        slow.SetResult(Result("late", 2));
        await load;

        Assert.IsNull(page.Card);
        Assert.AreEqual(0, page.Results.TotalNumberOfRecords);
        Assert.AreEqual(1, page.Stops);
    }

    // A newer response during the submit reload must suppress its queued scroll.
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SubmitScrollsOnlyAfterItsOwnCurrentReload(bool superseded)
    {
        var page = new TestPage();
        var slow = new TaskCompletionSource<PageResult>();
        page.Responses.Enqueue(Task.FromResult(Result("first", 1)));
        page.Responses.Enqueue(slow.Task);
        page.Responses.Enqueue(Task.FromResult(Result("new", 2)));
        await page.Load(1);
        page.FinishSave();

        var save = page.Submit();
        Assert.AreEqual(2, page.Requests.Count);
        if (superseded)
        {
            await page.Load(2);
        }
        slow.SetResult(Result("next", 2));
        await save;

        Assert.AreEqual(superseded ? "new" : "next", page.Card);
        Assert.AreEqual(superseded ? null : "next", page.Scroll);
    }

    // Leaving during the write must not stop playback on the next page or fetch again.
    [TestMethod]
    public async Task SaveFinishingAfterDisposalCannotRestartPage()
    {
        var page = new TestPage();
        page.Responses.Enqueue(Task.FromResult(Result("first", 1)));
        page.Responses.Enqueue(Task.FromResult(Result("unexpected", 1)));
        await page.Load(1);

        var save = page.Submit();
        page.Dispose();
        page.FinishSave();
        await save;

        Assert.AreEqual(1, page.Stops);
        Assert.AreEqual(1, page.Requests.Count);
        Assert.IsNull(page.Scroll);
        await page.Load(1);
        Assert.AreEqual(1, page.Requests.Count);
    }

    // A filter can change without changing the page number.
    [TestMethod]
    public async Task SaveCannotRestoreSlotAcrossFilterChange()
    {
        var page = new TestPage();
        page.Responses.Enqueue(Task.FromResult(Result("first", 1)));
        page.Responses.Enqueue(Task.FromResult(Result("filtered", 1)));
        page.Responses.Enqueue(Task.FromResult(Result("refreshed", 1)));
        await page.Load(1);

        var save = page.Submit();
        page.ChangeFilter();
        await page.Load(1);
        page.FinishSave();
        await save;

        Assert.AreEqual("refreshed", page.Card);
        Assert.AreEqual(1, page.Stops);
        Assert.IsNull(page.Scroll);
    }

    // A selection made after the write already includes the saved change.
    [TestMethod]
    public async Task FilterChangedDuringPlayerCleanupKeepsItsOwnResponse()
    {
        var page = new TestPage();
        page.Responses.Enqueue(Task.FromResult(Result("first", 1)));
        page.Responses.Enqueue(Task.FromResult(Result("filtered", 1)));
        page.Responses.Enqueue(Task.FromResult(Result("unexpected", 1)));
        await page.Load(1);
        page.FinishSave();

        var stop = page.DelayStop();
        var save = page.Submit();
        Assert.AreEqual(1, page.Stops);
        page.ChangeFilter();
        await page.Load(1);
        stop.SetResult();
        await save;

        Assert.AreEqual(2, page.Requests.Count);
        Assert.AreEqual("filtered", page.Card);
        Assert.IsNull(page.Scroll);
    }

    // When no newer load intervenes, render the actual last page.
    [TestMethod]
    public async Task CurrentRetryStillRendersLastPage()
    {
        var page = new TestPage();
        page.Responses.Enqueue(Task.FromResult(Result("gone", 2)));
        page.Responses.Enqueue(Task.FromResult(Result("last", 2)));

        await page.Load(3);

        CollectionAssert.AreEqual(new[] { 3, 2 }, page.Requests);
        Assert.AreEqual("last", page.Card);
        Assert.AreEqual(2, page.Results.CurrentPage);
    }
}
