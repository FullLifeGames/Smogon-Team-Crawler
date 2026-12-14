using Microsoft.Extensions.Caching.Distributed;
using SmogonTeamCrawler.Core.Data;
using SmogonTeamCrawler.Core.Util;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SmogonTeamCrawler.Core.Collector
{
    /// <summary>
    /// Collects teams from Smogon forums. With a persistent cache, a run only reads what changed since the last run.
    /// Team posts are found through Smogon's search (<see cref="CollectorOptions.UseSearch"/>): the first run searches all
    /// posts of a forum, later runs the posts since the last run, and only the pages with hits are read. Forums the search
    /// cannot cover are walked: the first walk reads every thread, later walks go up to the first known, unchanged thread
    /// and read the changed threads from their last known page on (plus pages with recent posts, see
    /// <see cref="CollectorOptions.RecentPageRefreshWindow"/>).
    /// </summary>
    public partial class TeamCollector : ICollector
    {
        private const int MaxFailedThreadPagesInARow = 5;

        /// <summary>
        /// The version of the page parser, stored with each page. 1: teams typed into posts. 2: lists of sets to choose
        /// from are no teams. 3: every different paste of a post. 4: no HTML in the teams of spoilers and quotes. Pages an older
        /// parser read are read again where this one finds other teams (<see cref="IsReadAgain"/>).
        /// </summary>
        public const int ParserVersion = 4;

        /// <summary>From this day on (UTC), Smogon's pages are minified: version 2 read only the first of several links side by side.</summary>
        private static readonly DateTime FirstMinifiedPages = new(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// The last year whose posts still typed teams more than now and then: random pages up to 2016 gave a typed team
        /// in 17 of 30, pages since 2017 outside team forums in none of about 3,100.
        /// </summary>
        private const int LastYearOfTypedTeams = 2016;

        /// <summary>
        /// Pages that may wait for their pastes while the next pages are read. About a minute of reading ahead, enough for
        /// most bursts of pastes, while the memory stays bounded (a waiting page holds its HTML, about 1 MB).
        /// </summary>
        private const int MaxPagesWaitingForPastes = 25;

        /// <summary>A run looks for at most this many threads that dropped out of a listing; the others stay until a later run.</summary>
        private const int MaxThreadsLookedFor = 50;

        private readonly CrawlStateStore _store;
        private readonly CollectorOptions _options;
        private readonly HttpClient _httpClient;
        private readonly SemaphoreSlim _pagesWaitingForPastes = new(MaxPagesWaitingForPastes);
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _pastesInFlight = new();
        private readonly Lazy<Task<ShowdownNames>> _showdownNames;
        private readonly PostSearch _postSearch;
        /// <summary>The forums collected so far, with the parameters they were collected with.</summary>
        private readonly Dictionary<string, (string Tier, bool PrefixUsage)> _collectedForums = [];
        /// <summary>Threads with teams that no listing shows any more, with the forum that listed them last (<see cref="FindUnlistedThreadsAsync"/>).</summary>
        private readonly Dictionary<long, string> _unlistedThreads;
        private int _threadsLookedFor;
        private int _failedThreadPagesInARow;
        private bool _searchUnavailable;

        public TeamCollector() : this(null)
        {
        }

        public TeamCollector(IDistributedCache? cache) : this(cache, null)
        {
        }

        public TeamCollector(IDistributedCache? cache, CollectorOptions? options)
        {
            _options = options ?? new CollectorOptions();
            _store = new CrawlStateStore(cache ?? new InMemoryDistributedCache());
            _httpClient = _options.HttpClient ?? Common.HttpClient;
            _showdownNames = new Lazy<Task<ShowdownNames>>(() => ShowdownNames.LoadAsync(_httpClient));
            _postSearch = new PostSearch(GetPageAsync);
            _unlistedThreads = _store.FindUnlistedThreads(_options.CacheKeys);
        }

        public async Task<IDictionary<string, ICollection<Team>>> Collect(IDictionary<string, string> tierToLinks, bool prefixUsage)
        {
            // Sequential on purpose: all forums live on one host, so parallel forums would not be faster
            // under the per-host request limit, only harder to follow.
            var collectedTeams = new Dictionary<string, ICollection<Team>>();
            var sinceLastRuns = await SearchSinceLastRunsAsync(tierToLinks).ConfigureAwait(false);
            foreach (var kv in tierToLinks)
            {
                await CollectFromForumAsync(collectedTeams, kv.Key, kv.Value, prefixUsage, sinceLastRuns).ConfigureAwait(false);
            }
            await FindUnlistedThreadsAsync(collectedTeams).ConfigureAwait(false);
            return collectedTeams;
        }

        public async Task CollectFromForum(IDictionary<string, ICollection<Team>> collectedTeams, string tier, string url, bool prefixUsage)
        {
            await CollectFromForumAsync(collectedTeams, tier, url, prefixUsage, sinceLastRuns: null).ConfigureAwait(false);
            await FindUnlistedThreadsAsync(collectedTeams).ConfigureAwait(false);
        }

        private async Task CollectFromForumAsync(IDictionary<string, ICollection<Team>> collectedTeams, string tier, string url, bool prefixUsage, ForumSearch? sinceLastRuns)
        {
            var forum = _store.GetForum(url) ?? new ForumCrawlState();
            var crawlStarted = DateTime.UtcNow;
            var searchedUntil = SearchedUntil(forum);

            string? summary = null;
            switch (GetDiscovery(tier, forum))
            {
                case Discovery.FirstSearch:
                    if (await GetNodeIdAsync(forum, url).ConfigureAwait(false) is long newNodeId
                        && await SearchForumsAsync([newNodeId], since: null).ConfigureAwait(false) is { } all
                        && all.Covers(newNodeId, since: null)
                        && !HasLegacyThreads(all.Result.Hits))
                    {
                        // Posts are covered up to the search, not up to now.
                        crawlStarted = all.StartedAt;
                        searchedUntil = all.StartedAt;
                        summary = await CollectBySearchAsync(forum, url, newNodeId, all.Result.Hits, firstRun: true).ConfigureAwait(false);
                        // A later listing walk stops at the threads without posts since.
                        forum.Watermark = new DateTimeOffset(all.StartedAt).ToUnixTimeSeconds();
                    }
                    break;
                case Discovery.LaterSearch when forum.LastCrawl != default && NodeId(forum, url) is long nodeId:
                    var since = SearchStart(searchedUntil);
                    var recent = sinceLastRuns != null && sinceLastRuns.NodeIds.Contains(nodeId)
                        ? sinceLastRuns
                        : await SearchForumsAsync([nodeId], since).ConfigureAwait(false);
                    // Also for a forum it does not cover, which would be walked for that day in every later run
                    searchedUntil = recent?.StartedAt ?? searchedUntil;
                    if (recent != null && recent.Covers(nodeId, since))
                    {
                        crawlStarted = recent.StartedAt;
                        summary = await CollectBySearchAsync(forum, url, nodeId, recent.Result.Hits, firstRun: false).ConfigureAwait(false);
                    }
                    break;
            }
            // An incremental walk keeps the known threads it does not reach. A forum without any is walked in full, as the
            // walked forums after 2026-11-26, which lost their threads to an unreadable listing.
            summary ??= await CollectByListingAsync(forum, url, incremental: forum.Complete && forum.Threads.Count > 0 && !_options.FullRefresh).ConfigureAwait(false);
            if (await RereadOutdatedPagesAsync(forum, url).ConfigureAwait(false) is > 0 and var reread)
            {
                summary += $", {reread} thread(s) read again by the new parser";
            }

            _collectedForums[url] = (tier, prefixUsage);
            var teamCount = 0;
            foreach (var (threadId, entry) in forum.Threads.ToList())
            {
                var state = _store.GetThread(threadId);
                if (state == null)
                {
                    continue;
                }
                if (state.ForumUrl.Length > 0 && state.ForumUrl != url)
                {
                    // Moved to another forum, which lists it from now on
                    forum.Threads.Remove(threadId);
                    continue;
                }
                if (_unlistedThreads.TryGetValue(threadId, out var lastForumUrl) && lastForumUrl == url)
                {
                    // Its teams follow once it was looked for
                    continue;
                }
                teamCount += AddTeams(collectedTeams, prefixUsage ? entry.Prefix : tier, state);
            }

            forum.Complete = true;
            forum.LastCrawl = crawlStarted;
            forum.SearchedUntil = searchedUntil;
            _store.SetForum(url, forum);

            Console.WriteLine($"{tier}: {summary}, {forum.Threads.Count} thread(s) known, {teamCount} team(s)");
        }

        /// <summary>Adds the teams of a thread; returns their number.</summary>
        private static int AddTeams(IDictionary<string, ICollection<Team>> collectedTeams, string identifier, ThreadCrawlState thread)
        {
            if (!collectedTeams.TryGetValue(identifier, out var teams))
            {
                teams = new List<Team>();
                collectedTeams.Add(identifier, teams);
            }
            var before = teams.Count;
            foreach (var team in thread.Pages.OrderBy(kv => kv.Key).SelectMany(kv => kv.Value.Teams))
            {
                teams.Add(team);
            }
            return teams.Count - before;
        }

        /// <summary>
        /// Reads where the threads with teams are that no listing shows any more, and adds their teams. A moved thread keeps
        /// its date, so a walk of its new forum can stop before it; its page names that forum, which lists it from then on.
        /// Until its page was read, a thread stays in its old forum. Deleted and merged threads, and those in a forum that is
        /// not crawled, drop out.
        /// </summary>
        private async Task FindUnlistedThreadsAsync(IDictionary<string, ICollection<Team>> collectedTeams)
        {
            foreach (var (threadId, oldForumUrl) in _unlistedThreads.OrderBy(kv => kv.Key).ToList())
            {
                _unlistedThreads.Remove(threadId);
                var thread = _store.GetThread(threadId)!;
                if (thread.ForumUrl != oldForumUrl)
                {
                    // The listing of another forum showed it in this run
                    continue;
                }
                if (_threadsLookedFor < MaxThreadsLookedFor)
                {
                    _threadsLookedFor++;
                    await LookForThreadAsync(threadId, thread).ConfigureAwait(false);
                }
                if (_collectedForums.TryGetValue(thread.ForumUrl, out var forum) && _store.GetForum(thread.ForumUrl)!.Threads.TryGetValue(threadId, out var entry))
                {
                    AddTeams(collectedTeams, forum.PrefixUsage ? entry.Prefix : forum.Tier, thread);
                }
            }
        }

        /// <summary>Puts a thread into the list of the forum its page names. If the page cannot be read, nothing changes.</summary>
        private async Task LookForThreadAsync(long threadId, ThreadCrawlState thread)
        {
            var (site, failure) = await GetThreadPageAsync(thread.Url).ConfigureAwait(false);
            if (failure == ThreadUpdate.Failed)
            {
                return;
            }
            var place = site != null ? SmogonPages.GetThreadPlace(site) : null;
            if (site != null && place == null)
            {
                Console.WriteLine($"{thread.Url} does not name its forum; it is looked for again next run");
                return;
            }

            var oldForumUrl = thread.ForumUrl;
            // A merged thread leads to the one that has its posts now.
            var newForumUrl = place?.ThreadId == threadId ? place.Value.ForumUrl : null;
            if (newForumUrl != oldForumUrl && _store.GetForum(oldForumUrl) is { } oldForum && oldForum.Threads.Remove(threadId))
            {
                _store.SetForum(oldForumUrl, oldForum);
            }
            if (newForumUrl != null && _store.GetForum(newForumUrl) is { } newForum)
            {
                newForum.Threads[threadId] = new ForumThreadEntry { Url = thread.Url, Prefix = place!.Value.Prefix };
                _store.SetForum(newForumUrl, newForum);
                thread.ForumUrl = newForumUrl;
                Console.WriteLine($"{thread.Url} left the listing of {oldForumUrl} and is in {newForumUrl}");
            }
            else
            {
                thread.Gone = true;
                Console.WriteLine($"{thread.Url} left the listing of {oldForumUrl} and is gone{(newForumUrl != null ? ": " + newForumUrl + " is not crawled" : "")}");
            }
            _store.SetThread(threadId, thread);
        }

        private enum Discovery
        {
            /// <summary>Walk the forum listing.</summary>
            Listing,
            /// <summary>Search all posts of a forum crawled for the first time.</summary>
            FirstSearch,
            /// <summary>Search the posts since the last run.</summary>
            LaterSearch,
        }

        private Discovery GetDiscovery(string tier, ForumCrawlState forum)
        {
            if (!_options.UseSearch || _options.FullRefresh || _options.SearchQueries.Count == 0
                || _options.ListingForums.Any(name => tier.Contains(name, StringComparison.OrdinalIgnoreCase)))
            {
                return Discovery.Listing;
            }
            return forum.Complete ? Discovery.LaterSearch : Discovery.FirstSearch;
        }

        private static long? NodeId(ForumCrawlState forum, string url) => forum.NodeId != 0 ? forum.NodeId : SmogonPages.GetForumId(url);

        /// <summary>The node ID of a forum; a forum without one in its URL (".../forums/gen1/") has it on its listing page.</summary>
        private async Task<long?> GetNodeIdAsync(ForumCrawlState forum, string url)
        {
            if (NodeId(forum, url) is long known)
            {
                return known;
            }
            var site = await GetPageAsync(url).ConfigureAwait(false);
            SmogonPages.EnsureTemplate(site, url, "forum_view");
            forum.NodeId = SmogonPages.GetNodeId(site) ?? 0;
            return forum.NodeId != 0 ? forum.NodeId : null;
        }

        private static DateTime SearchedUntil(ForumCrawlState forum) => forum.SearchedUntil != default ? forum.SearchedUntil : forum.LastCrawl;

        /// <summary>
        /// The search for posts since a run starts the day before it, for a margin: hits on pages read since cost no request.
        /// </summary>
        private static DateTime SearchStart(DateTime searchedUntil) => searchedUntil.Date.AddDays(-1);

        /// <summary>A search of forums, with the time it started: the forums are covered up to then.</summary>
        private sealed record ForumSearch(IReadOnlyCollection<long> NodeIds, DateTime? Since, DateTime StartedAt, SearchResult Result)
        {
            /// <summary>Whether the search found all posts of the forum from <paramref name="since"/> on (all of them for null).</summary>
            public bool Covers(long nodeId, DateTime? since) =>
                NodeIds.Contains(nodeId) && !Result.Uncovered.Contains(nodeId) && (Since == null || Since <= since);
        }

        /// <summary>Null if the search is not available; then the forums of the rest of the run are walked.</summary>
        private async Task<ForumSearch?> SearchForumsAsync(IReadOnlyList<long> nodeIds, DateTime? since)
        {
            if (_searchUnavailable)
            {
                return null;
            }
            var startedAt = DateTime.UtcNow;
            var result = await _postSearch.SearchAsync(_options.SearchQueries, nodeIds, since).ConfigureAwait(false);
            if (result == null)
            {
                _searchUnavailable = true;
                return null;
            }
            return new ForumSearch(nodeIds, since, startedAt, result);
        }

        /// <summary>
        /// One search for the posts since the last search of all forums crawled before, from the oldest last search on.
        /// Null if there are none (or no search).
        /// </summary>
        private async Task<ForumSearch?> SearchSinceLastRunsAsync(IDictionary<string, string> tierToLinks)
        {
            var forums = new List<(long NodeId, DateTime SearchedUntil)>();
            foreach (var (tier, url) in tierToLinks)
            {
                var forum = _store.GetForum(url);
                if (forum != null && forum.LastCrawl != default && GetDiscovery(tier, forum) == Discovery.LaterSearch && NodeId(forum, url) is long nodeId)
                {
                    forums.Add((nodeId, SearchedUntil(forum)));
                }
            }
            if (forums.Count == 0)
            {
                return null;
            }
            return await SearchForumsAsync(forums.Select(f => f.NodeId).Distinct().ToList(), SearchStart(forums.Min(f => f.SearchedUntil))).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether hits are in threads of a state of crawler version 2.x. Such a forum is walked: the walk takes the threads
        /// over that did not change since and reads only the others.
        /// </summary>
        private bool HasLegacyThreads(IReadOnlyList<SearchHit> hits)
        {
            var legacy = hits.Select(hit => hit.ThreadUrl).Distinct().FirstOrDefault(threadUrl => _store.GetLegacyThread(threadUrl) != null);
            if (legacy != null)
            {
                Console.WriteLine($"{legacy} is stored by crawler version 2.x; the forum listing is walked to take its threads over.");
            }
            return legacy != null;
        }

        private sealed record SearchedThread(string Url, string Prefix, List<SearchHit> Hits);

        /// <summary>
        /// Reads the pages of the forum's search hits that were not read since the post, and pages whose likes are due
        /// (<see cref="RefreshDue"/>). Threads that failed before are read as in a listing walk. On the <paramref name="firstRun"/>,
        /// the search covers all pages a thread had: a later listing walk reads on from its last page.
        /// </summary>
        private async Task<string> CollectBySearchAsync(ForumCrawlState forum, string url, long nodeId, IReadOnlyList<SearchHit> hits, bool firstRun)
        {
            forum.NodeId = nodeId;
            // A forum without node ID in its URL is shown with its slug; renamed ones with an ID by their new one.
            var forumHits = hits.Where(hit => hit.ForumUrl == url || SmogonPages.GetForumId(hit.ForumUrl) == nodeId).ToList();
            var jobs = new Dictionary<long, SearchedThread>();
            foreach (var threadHits in forumHits.GroupBy(hit => hit.ThreadId))
            {
                var newest = threadHits.MaxBy(hit => hit.PostDate)!;
                var known = forum.Threads.GetValueOrDefault(threadHits.Key);
                var prefix = newest.Prefix.Length > 0 ? newest.Prefix : known?.Prefix ?? "";
                forum.Threads[threadHits.Key] = new ForumThreadEntry { Url = newest.ThreadUrl, Prefix = prefix };

                var state = _store.GetThread(threadHits.Key);
                var unread = threadHits
                    .Where(hit => state == null || !state.Pages.TryGetValue(hit.Page, out var page) || page.FetchedAt <= hit.PostDate)
                    .ToList();
                if (unread.Count > 0)
                {
                    jobs[threadHits.Key] = new SearchedThread(newest.ThreadUrl, prefix, unread);
                }
                else if (state != null && (state.ForumUrl != url || state.Url != newest.ThreadUrl))
                {
                    // Moved here or renamed
                    state.ForumUrl = url;
                    state.Url = newest.ThreadUrl;
                    _store.SetThread(threadHits.Key, state);
                }
            }

            var duePages = new Dictionary<long, List<int>>();
            if (_options.RecentPageRefreshWindow > TimeSpan.Zero)
            {
                var now = DateTime.UtcNow;
                foreach (var (threadId, entry) in forum.Threads)
                {
                    var due = _store.GetThread(threadId)?.Pages.Where(kv => RefreshDue(kv.Value, now)).Select(kv => kv.Key).ToList();
                    if (due?.Count > 0)
                    {
                        duePages[threadId] = due;
                        jobs.TryAdd(threadId, new SearchedThread(entry.Url, entry.Prefix, []));
                    }
                }
            }

            var updatedThreads = 0;
            var stored = new List<Task>();
            try
            {
                foreach (var (threadId, job) in jobs)
                {
                    var pages = job.Hits.Select(hit => hit.Page).Concat(duePages.GetValueOrDefault(threadId) ?? []).Distinct().Order().ToList();
                    var (result, threadStored) = await UpdateSearchedThreadAsync(threadId, job, pages, url, firstRun).ConfigureAwait(false);
                    stored.Add(threadStored);
                    if (result == ThreadUpdate.Updated)
                    {
                        updatedThreads++;
                    }
                    if (result == ThreadUpdate.Failed)
                    {
                        // Its latest post is unknown (0), so the retry reads it.
                        forum.RetryThreads[threadId] = new ThreadListItem { ThreadId = threadId, Url = job.Url, Prefix = job.Prefix, LastPage = pages.Max() };
                    }
                }
                foreach (var item in forum.RetryThreads.Values.Where(item => !jobs.ContainsKey(item.ThreadId)).ToList())
                {
                    var (result, threadStored) = await UpdateThreadAsync(item, url).ConfigureAwait(false);
                    stored.Add(threadStored);
                    if (result == ThreadUpdate.Updated)
                    {
                        updatedThreads++;
                    }
                    if (result != ThreadUpdate.Failed)
                    {
                        forum.RetryThreads.Remove(item.ThreadId);
                    }
                }
            }
            catch
            {
                await WhenAllIgnoringErrors(stored).ConfigureAwait(false);
                throw;
            }
            await Task.WhenAll(stored).ConfigureAwait(false);

            return $"{forumHits.Count} search hit(s), {updatedThreads} thread(s) updated";
        }

        /// <summary>
        /// In search runs, a page with teams younger than <see cref="CollectorOptions.RecentPageRefreshWindow"/> is read again
        /// once its newest team is twice as old as at the last read. Likes come in early, so the reads thin out. A page with a
        /// team without author is read in any case.
        /// </summary>
        private bool RefreshDue(PageCrawlState page, DateTime now)
        {
            if (page.Teams.Count == 0)
            {
                return false;
            }
            if (page.Teams.Any(team => string.IsNullOrEmpty(team.PostedBy)))
            {
                // Read on 2026-11-26 without authors, and with the time of reading as post date (10 pages)
                return true;
            }
            var posted = page.Teams.Max(team => team.PostDate);
            var age = now - posted;
            return age <= _options.RecentPageRefreshWindow && age >= 2 * (page.FetchedAt - posted);
        }

        /// <summary>Walks the listing of a forum and updates the threads with new posts.</summary>
        private async Task<string> CollectByListingAsync(ForumCrawlState forum, string url, bool incremental)
        {
            var oldWatermark = forum.Watermark;
            var newWatermark = oldWatermark;

            // Listings are sorted by latest post. Once a non-sticky thread is not newer than the last run,
            // every thread after it is unchanged too.
            var listed = new List<ThreadListItem>();
            var pages = 1;
            var listingPages = 0;
            var walkedAllPages = true;
            for (var page = 1; page <= pages; page++)
            {
                var pageUrl = SmogonPages.PageUrl(url, page);
                var site = await GetPageAsync(pageUrl).ConfigureAwait(false);
                SmogonPages.EnsureTemplate(site, pageUrl, "forum_view");
                listingPages++;
                if (page == 1)
                {
                    pages = SmogonPages.GetNumberOfPages(site);
                    forum.NodeId = SmogonPages.GetNodeId(site) ?? forum.NodeId;
                }

                var items = ForumListingParser.Parse(site);
                if (items.Count == 0 && pages == 1 && ForumListingParser.IsNoThreads(site))
                {
                    // Threads known from before are kept, not taken for deleted. One that moved goes once its new forum lists it.
                    walkedAllPages = false;
                    break;
                }
                if (items.Count == 0)
                {
                    // A complete walk takes the threads it does not list for deleted: on 2026-11-26, when no listing
                    // could be read, the walked forums lost all their threads.
                    throw new UnexpectedPageException(pageUrl, "no thread could be read from the forum listing");
                }
                var reachedKnownThreads = false;
                foreach (var item in items)
                {
                    listed.Add(item);
                    newWatermark = Math.Max(newWatermark, item.LatestPostTimestamp);
                    if (incremental && !item.Sticky && item.LatestPostTimestamp <= oldWatermark)
                    {
                        reachedKnownThreads = true;
                    }
                }
                if (reachedKnownThreads)
                {
                    walkedAllPages = page == pages;
                    break;
                }
            }

            var updatedThreads = 0;
            var seen = new HashSet<long>();
            var toUpdate = new List<ThreadListItem>();
            foreach (var item in listed)
            {
                // The same thread can show up twice if the listing shifted while paging.
                if (seen.Add(item.ThreadId))
                {
                    forum.Threads[item.ThreadId] = new ForumThreadEntry { Url = item.Url, Prefix = item.Prefix };
                    toUpdate.Add(item);
                }
            }
            toUpdate.AddRange(forum.RetryThreads.Values.Where(item => !seen.Contains(item.ThreadId)));

            var stored = new List<Task>();
            try
            {
                foreach (var item in toUpdate)
                {
                    // Threads to retry are read even without new posts.
                    var coveredUntil = incremental && !forum.RetryThreads.ContainsKey(item.ThreadId) ? oldWatermark : 0;
                    var (result, threadStored) = await UpdateThreadAsync(item, url, coveredUntil).ConfigureAwait(false);
                    stored.Add(threadStored);
                    if (result == ThreadUpdate.Updated)
                    {
                        updatedThreads++;
                    }
                    if (result == ThreadUpdate.Failed)
                    {
                        forum.RetryThreads[item.ThreadId] = item;
                    }
                    else
                    {
                        forum.RetryThreads.Remove(item.ThreadId);
                    }
                }
            }
            catch
            {
                // The crawl stops. Threads read before are still stored, once their pastes are in.
                await WhenAllIgnoringErrors(stored).ConfigureAwait(false);
                throw;
            }
            // The teams below come from the stored threads.
            await Task.WhenAll(stored).ConfigureAwait(false);

            if (walkedAllPages)
            {
                // Threads missing from a complete listing were deleted or moved away. Those with teams are looked for first.
                foreach (var threadId in forum.Threads.Keys.Where(id => !seen.Contains(id)).ToList())
                {
                    forum.RetryThreads.Remove(threadId);
                    if (_store.GetThread(threadId) is { HasTeams: true } thread && thread.ForumUrl == url)
                    {
                        _unlistedThreads[threadId] = url;
                    }
                    else
                    {
                        forum.Threads.Remove(threadId);
                    }
                }
            }

            forum.Watermark = newWatermark;
            return $"{listingPages} listing page(s) read, {updatedThreads} thread(s) updated";
        }

        private enum ThreadUpdate
        {
            Unchanged,
            Updated,
            /// <summary>The thread is gone or not accessible (404, 403, 410).</summary>
            Gone,
            /// <summary>The thread could not be read and is tried again next run.</summary>
            Failed,
        }

        /// <summary>
        /// Brings the stored state of a listed thread up to date. Returns once all pages are read; the pastes of the last
        /// pages may still be on their way, and <c>Stored</c> completes when the thread is stored with them.
        /// </summary>
        /// <param name="coveredUntil">Posts up to this timestamp were covered by the last run: a thread whose latest post is
        /// not newer and that the first search found no teams in (no state), or whose latest post the search left unknown,
        /// is not read.</param>
        private async Task<(ThreadUpdate Result, Task Stored)> UpdateThreadAsync(ThreadListItem item, string forumUrl, long coveredUntil = 0)
        {
            var state = _store.GetThread(item.ThreadId);
            var covered = !_options.FullRefresh && item.LatestPostTimestamp != 0 && item.LatestPostTimestamp <= coveredUntil
                && (state == null || state.LatestPostTimestamp == 0);
            if (covered && state == null)
            {
                return (ThreadUpdate.Unchanged, Task.CompletedTask);
            }
            var migrated = false;
            if (state == null)
            {
                state = MigrateLegacyState(item);
                migrated = state != null;
            }

            // A latest post of 0 is unknown: a thread to retry after a search run.
            var changed = !covered && (_options.FullRefresh
                || state == null
                || state.NumberOfPages == 0
                || item.LatestPostTimestamp == 0
                || state.LatestPostTimestamp != item.LatestPostTimestamp);
            if (!changed)
            {
                if (migrated || state!.ForumUrl != forumUrl || state.Url != item.Url)
                {
                    state!.ForumUrl = forumUrl;
                    state.Url = item.Url;
                    _store.SetThread(item.ThreadId, state);
                }
                return (ThreadUpdate.Unchanged, Task.CompletedTask);
            }

            state ??= new ThreadCrawlState();
            var listedLastPage = Math.Max(1, item.LastPage);
            var firstPage = _options.FullRefresh || state.NumberOfPages == 0
                ? 1
                : Math.Min(state.NumberOfPages, listedLastPage);

            var pagesToRead = new List<int>();
            if (_options.RecentPageRefreshWindow > TimeSpan.Zero)
            {
                var recentSince = DateTime.Now - _options.RecentPageRefreshWindow;
                pagesToRead.AddRange(state.Pages
                    .Where(kv => kv.Key < firstPage && kv.Value.NewestPostDate >= recentSince)
                    .Select(kv => kv.Key)
                    .OrderBy(page => page));
            }
            for (var page = firstPage; page <= listedLastPage; page++)
            {
                pagesToRead.Add(page);
            }

            Console.WriteLine($"Reading {item.Url} (page {FormatPages(pagesToRead)} of {listedLastPage})");

            var read = await ReadPagesAsync(item.Url, item.Prefix, pagesToRead, listedLastPage, extendToEnd: true).ConfigureAwait(false);
            if (read.Result != ThreadUpdate.Updated)
            {
                return (read.Result, Task.CompletedTask);
            }
            return (ThreadUpdate.Updated, StoreThreadAsync(item.ThreadId, item.Url, forumUrl, state, read.NumberOfPages, read.Analyses, item.LatestPostTimestamp));
        }

        /// <summary>
        /// Whether this parser reads a page again that an older one read (<see cref="ParserVersion"/>):
        /// <list type="bullet">
        /// <item>Version 0 missed teams typed into posts: its pages without teams up to <see cref="LastYearOfTypedTeams"/>,
        /// and those of team forums (Rate My Team, team showcases, the teams of a tier), which typed them for longer.</item>
        /// <item>Version 1 took lists of sets for teams: its pages with teams.</item>
        /// <item>Version 2 missed linked pastes on minified pages (<see cref="FirstMinifiedPages"/>): those with teams, as it
        /// read the first link.</item>
        /// <item>All before version 4 left HTML in the teams of spoilers: the pages with a team that is not whole without it
        /// (<see cref="IsBroken"/>).</item>
        /// </list>
        /// </summary>
        internal static bool IsReadAgain(PageCrawlState page, string forumUrl) => page.ParserVersion switch
        {
            < 4 when page.Teams.Any(team => IsBroken(team.TeamString)) => true,
            0 => page.Teams.Count == 0 && (page.NewestPostDate.Year <= LastYearOfTypedTeams || TeamForumRegex().IsMatch(forumUrl)),
            1 => page.Teams.Count > 0,
            2 => page.Teams.Count > 0 && page.FetchedAt >= FirstMinifiedPages,
            _ => false,
        };

        [GeneratedRegex(@"/forums/[^/]*(team|rmt|rate-my|showcase)[^/]*/$", RegexOptions.IgnoreCase)]
        private static partial Regex TeamForumRegex();

        /// <summary>
        /// Whether a team of a parser before version 4 needs its page: lines that started with HTML were skipped, often the name
        /// of a Pokémon. A team that started with HTML can have the text of the post before it, and is then left out of the output.
        /// </summary>
        private static bool IsBroken(string team)
        {
            var text = RemoveStoredHtml(team);
            return BrokenTeamRegex().IsMatch(text) || (HtmlStartRegex().IsMatch(team) && LongLineRegex().IsMatch(text));
        }

        // A Pokémon that starts with its ability or spread, or the rest of a tag
        [GeneratedRegex(@"(?:^|\n[ \t]*\n)\s*(?:Ability|EVs|Level|Shiny|Tera Type): |=""[^""\n]*""[^\n]*>")]
        private static partial Regex BrokenTeamRegex();

        [GeneratedRegex(@"^\s*(?:<[a-z]|[a-z-]+="")")]
        private static partial Regex HtmlStartRegex();

        // Transformer.TeamTransformer leaves out teams with such a line
        [GeneratedRegex(@"[^\n]{62}")]
        private static partial Regex LongLineRegex();

        // Until 2026-12-13, the tag of an image had a line per attribute. Only the first one went with the skipped lines.
        [GeneratedRegex(@"^[ \t]*(?:(?:[a-z-]+=""[^""\n]*""[ \t]*)+/?>?|/?>)[ \t]*\n", RegexOptions.Multiline)]
        private static partial Regex AttributeLineRegex();

        /// <summary>
        /// Takes the HTML out of the teams that parsers before version 4 left in them, which saves reading most of their pages
        /// again. Returns whether there was any.
        /// </summary>
        private static bool RemoveStoredHtml(IEnumerable<PageCrawlState> pages)
        {
            var found = false;
            foreach (var team in pages.Where(page => page.ParserVersion < 4).SelectMany(page => page.Teams))
            {
                var text = RemoveStoredHtml(team.TeamString);
                if (text != team.TeamString)
                {
                    team.TeamString = text;
                    found = true;
                }
            }
            return found;
        }

        private static string RemoveStoredHtml(string team) => AttributeLineRegex().Replace(RemoveHtml(team), "");

        /// <summary>
        /// Reads the pages again that an older parser read and this one may find other teams on (<see cref="IsReadAgain"/>).
        /// Pages that cannot be read now are tried again next run. Returns the number of threads read.
        /// </summary>
        private async Task<int> RereadOutdatedPagesAsync(ForumCrawlState forum, string url)
        {
            var updatedThreads = 0;
            var stored = new List<Task>();
            try
            {
                foreach (var (threadId, entry) in forum.Threads.ToList())
                {
                    var state = _store.GetThread(threadId);
                    if (state == null || (state.ForumUrl.Length > 0 && state.ForumUrl != url))
                    {
                        continue;
                    }
                    var pages = state.Pages
                        .Where(kv => IsReadAgain(kv.Value, url))
                        .Select(kv => kv.Key)
                        .Order()
                        .ToList();
                    if (RemoveStoredHtml(state.Pages.Where(kv => !pages.Contains(kv.Key)).Select(kv => kv.Value)))
                    {
                        _store.SetThread(threadId, state);
                    }
                    if (pages.Count == 0)
                    {
                        continue;
                    }

                    var threadUrl = state.Url.Length > 0 ? state.Url : entry.Url;
                    Console.WriteLine($"Reading {threadUrl} again (page {FormatPages(pages)}, read by an older parser)");
                    var read = await ReadPagesAsync(threadUrl, entry.Prefix, pages, int.MaxValue, extendToEnd: false).ConfigureAwait(false);
                    if (read.Result == ThreadUpdate.Gone)
                    {
                        // Nothing to find any more
                        RemoveStoredHtml(state.Pages.Values);
                        pages.ForEach(page => state.Pages[page].ParserVersion = ParserVersion);
                        _store.SetThread(threadId, state);
                    }
                    if (read.Result != ThreadUpdate.Updated)
                    {
                        continue;
                    }
                    updatedThreads++;
                    // The latest post and the pages read up to stay as they are: a later run reads on from there.
                    stored.Add(StoreThreadAsync(threadId, threadUrl, url, state, read.NumberOfPages, read.Analyses, latestPostTimestamp: null));
                }
            }
            catch
            {
                await WhenAllIgnoringErrors(stored).ConfigureAwait(false);
                throw;
            }
            await Task.WhenAll(stored).ConfigureAwait(false);
            return updatedThreads;
        }

        /// <summary>
        /// Reads the given pages of a thread found by search; see <see cref="UpdateThreadAsync"/> for the result. On the
        /// <paramref name="firstRun"/>, the thread's pages count as read up to its current last page.
        /// </summary>
        private async Task<(ThreadUpdate Result, Task Stored)> UpdateSearchedThreadAsync(long threadId, SearchedThread job, List<int> pages, string forumUrl, bool firstRun)
        {
            var state = _store.GetThread(threadId) ?? new ThreadCrawlState();
            Console.WriteLine($"Reading {job.Url} (page {FormatPages(pages)}, found by search)");

            var expectedPosts = job.Hits
                .Where(hit => hit.PostId != null)
                .GroupBy(hit => hit.Page)
                .ToDictionary(group => group.Key, group => group.Select(hit => hit.PostId!.Value).ToList());
            var read = await ReadPagesAsync(job.Url, job.Prefix, pages, int.MaxValue, extendToEnd: false, expectedPosts).ConfigureAwait(false);
            if (read.Result != ThreadUpdate.Updated)
            {
                return (read.Result, Task.CompletedTask);
            }

            // Posts deleted between search and read move a post to an earlier page; its link leads to where it is now.
            var numberOfPages = read.NumberOfPages;
            foreach (var postId in read.MissingPosts)
            {
                var postUrl = job.Url + "post-" + postId;
                var (site, failure) = await GetThreadPageAsync(postUrl).ConfigureAwait(false);
                if (failure != null)
                {
                    // Deleted, or the odd page is counted towards stopping the crawl
                    continue;
                }
                var page = SmogonPages.GetCurrentPage(site!);
                numberOfPages = SmogonPages.GetNumberOfPages(site!);
                if (!read.Analyses.Any(analysis => analysis.Page == page))
                {
                    Console.WriteLine($"Post {postId} is on page {page} now");
                    read.Analyses.Add((page, await StartPageAnalysisAsync(job.Url, page, site!, job.Prefix).ConfigureAwait(false)));
                }
            }
            // The latest post stays unknown (0): a listing walk reads the last page again, and the pages after it.
            return (ThreadUpdate.Updated, StoreThreadAsync(threadId, job.Url, forumUrl, state, numberOfPages, read.Analyses, latestPostTimestamp: firstRun ? 0 : null));
        }

        private sealed record PagesRead(ThreadUpdate Result, int NumberOfPages, List<(int Page, Task<PageCrawlState> State)> Analyses, List<long> MissingPosts);

        /// <summary>
        /// Reads pages of a thread in order and starts their analysis. A page beyond the end (posts were deleted) is replaced
        /// by the real last page; with <paramref name="extendToEnd"/>, the pages the thread grew by are read as well.
        /// Posts of <paramref name="expectedPosts"/> that are not on their page are returned.
        /// </summary>
        private async Task<PagesRead> ReadPagesAsync(string threadUrl, string? prefix, List<int> pagesToRead, int numberOfPages, bool extendToEnd, Dictionary<int, List<long>>? expectedPosts = null)
        {
            var analyses = new List<(int Page, Task<PageCrawlState> State)>();
            var missingPosts = new List<long>();
            var complete = false;
            try
            {
                for (var i = 0; i < pagesToRead.Count; i++)
                {
                    var page = pagesToRead[i];
                    if (page > numberOfPages)
                    {
                        // The thread got shorter: the posts expected there are elsewhere now.
                        missingPosts.AddRange(pagesToRead.Skip(i).SelectMany(rest => expectedPosts?.GetValueOrDefault(rest) ?? []));
                        break;
                    }

                    var pageUrl = SmogonPages.PageUrl(threadUrl, page);
                    var (site, failure) = await GetThreadPageAsync(pageUrl).ConfigureAwait(false);
                    if (failure != null)
                    {
                        return new PagesRead(failure.Value, numberOfPages, [], []);
                    }

                    numberOfPages = SmogonPages.GetNumberOfPages(site!);
                    if (page > numberOfPages)
                    {
                        // Posts were deleted and the requested page no longer exists; Smogon served the last page instead.
                        // Read the real last page next (unless it was read already); the loop then stops at the missing pages.
                        if (!pagesToRead.Contains(numberOfPages))
                        {
                            pagesToRead.Insert(i + 1, numberOfPages);
                        }
                        if (expectedPosts != null && expectedPosts.Remove(page, out var moved))
                        {
                            expectedPosts[numberOfPages] = [.. expectedPosts.GetValueOrDefault(numberOfPages) ?? [], .. moved];
                        }
                        continue;
                    }
                    if (extendToEnd && i == pagesToRead.Count - 1 && numberOfPages > page)
                    {
                        // More pages than the listing showed
                        for (var extra = page + 1; extra <= numberOfPages; extra++)
                        {
                            pagesToRead.Add(extra);
                        }
                    }
                    if (expectedPosts != null && expectedPosts.TryGetValue(page, out var posts))
                    {
                        missingPosts.AddRange(posts.Where(postId => !site!.Contains($"id=\"js-post-{postId}\"")));
                    }

                    analyses.Add((page, await StartPageAnalysisAsync(threadUrl, page, site!, prefix).ConfigureAwait(false)));
                }
                complete = true;
            }
            finally
            {
                if (!complete)
                {
                    // The thread is not stored; the pastes its pages are still fetching are kept all the same.
                    analyses.ForEach(analysis => IgnoreErrors(analysis.State));
                }
            }
            return new PagesRead(ThreadUpdate.Updated, numberOfPages, analyses, missingPosts);
        }

        /// <summary>
        /// A thread page, or why the thread is skipped: gone (404, 403, 410), not to be loaded or not a thread page.
        /// A single thread that fails is skipped and retried next run; many in a row mean the markup changed or the site
        /// is down, and the crawl stops.
        /// </summary>
        private async Task<(string? Site, ThreadUpdate? Failure)> GetThreadPageAsync(string pageUrl)
        {
            string site;
            try
            {
                site = await GetPageAsync(pageUrl).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                Console.WriteLine($"Skipping {pageUrl}: HTTP {(int)e.StatusCode!}");
                return (null, ThreadUpdate.Gone);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                // Still failing after the retries: server error, connection, timeout (requests are never cancelled otherwise)
                if (++_failedThreadPagesInARow >= MaxFailedThreadPagesInARow)
                {
                    throw;
                }
                Console.WriteLine($"Skipping thread, tried again next run: {pageUrl} could not be loaded ({e.Message})");
                return (null, ThreadUpdate.Failed);
            }
            try
            {
                // A page that cannot be read in full is skipped and its stored teams are kept.
                SmogonPages.ReadPosts(site, pageUrl);
                _failedThreadPagesInARow = 0;
            }
            catch (UnexpectedPageException e)
            {
                if (++_failedThreadPagesInARow >= MaxFailedThreadPagesInARow)
                {
                    throw;
                }
                Console.WriteLine("Skipping thread: " + e.Message);
                return (null, ThreadUpdate.Failed);
            }
            return (site, null);
        }

        /// <param name="latestPostTimestamp">The latest post of the listing, 0 (unknown) for a thread found by the first search
        /// of its forum. Null for a thread found by a later search, whose pages in between are still unread: a later listing
        /// walk then reads on from the last page it read itself.</param>
        private async Task StoreThreadAsync(long threadId, string threadUrl, string forumUrl, ThreadCrawlState state, int numberOfPages, List<(int Page, Task<PageCrawlState> State)> analyses, long? latestPostTimestamp)
        {
            foreach (var (page, analysis) in analyses)
            {
                state.Pages[page] = await analysis.ConfigureAwait(false);
            }
            foreach (var stalePage in state.Pages.Keys.Where(page => page > numberOfPages).ToList())
            {
                state.Pages.Remove(stalePage);
            }
            if (latestPostTimestamp is long timestamp)
            {
                state.NumberOfPages = numberOfPages;
                state.LatestPostTimestamp = timestamp;
            }
            else
            {
                state.NumberOfPages = Math.Min(state.NumberOfPages, numberOfPages);
            }
            state.Url = threadUrl;
            state.ForumUrl = forumUrl;
            _store.SetThread(threadId, state);
        }

        /// <summary>
        /// Starts parsing a page and returns without waiting for its pastes: they are fetched while the next Smogon pages
        /// are read (other hosts, so the request limit of either is unaffected). Waits while too many pages still wait for pastes.
        /// </summary>
        private async Task<Task<PageCrawlState>> StartPageAnalysisAsync(string url, int page, string site, string? prefix)
        {
            await _pagesWaitingForPastes.WaitAsync().ConfigureAwait(false);
            var fetchedAt = DateTime.UtcNow;
            return AnalyzeAsync();

            async Task<PageCrawlState> AnalyzeAsync()
            {
                try
                {
                    return await AnalyzePageAsync(url, page, site, prefix, fetchedAt).ConfigureAwait(false);
                }
                finally
                {
                    _pagesWaitingForPastes.Release();
                }
            }
        }

        private static void IgnoreErrors(Task task) => task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        private static async Task WhenAllIgnoringErrors(IEnumerable<Task> tasks)
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // The error that stopped the crawl matters more.
            }
        }

        [GeneratedRegex("/page-(\\d+)#")]
        private static partial Regex TeamUrlPageRegex();

        /// <summary>
        /// Converts an entry of crawler versions before 3.0 into the new state. If the latest post and the page count still
        /// match the listing, the thread counts as unchanged and is not read at all; otherwise it is read from its last known page on.
        /// </summary>
        private ThreadCrawlState? MigrateLegacyState(ThreadListItem item)
        {
            var legacy = _store.GetLegacyThread(item.Url);
            if (legacy?.CollectedTeams == null)
            {
                return null;
            }

            var state = new ThreadCrawlState
            {
                Url = item.Url,
                NumberOfPages = Math.Max(1, legacy.NumberOfPages),
            };
            foreach (var team in legacy.CollectedTeams)
            {
                var pageMatch = TeamUrlPageRegex().Match(team.URL ?? "");
                var page = pageMatch.Success ? int.Parse(pageMatch.Groups[1].Value) : 1;
                if (!state.Pages.TryGetValue(page, out var pageState))
                {
                    pageState = new PageCrawlState();
                    state.Pages[page] = pageState;
                }
                pageState.Teams.Add(team);
                if (team.PostDate > pageState.NewestPostDate)
                {
                    pageState.NewestPostDate = team.PostDate;
                }
            }

            if (legacy.NumberOfPages == item.LastPage
                && TryParseDisplayDate(item.LatestPostDisplayDate, out var latestPost)
                && latestPost == legacy.LastPost)
            {
                state.LatestPostTimestamp = item.LatestPostTimestamp;
            }
            return state;
        }

        private static bool TryParseDisplayDate(string displayDate, out DateTime date) =>
            DateTime.TryParseExact(displayDate.Replace("at ", ""), "MMM d, yyyy h:mm tt", CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out date);

        private static string FormatPages(IList<int> pages)
        {
            var parts = new List<string>();
            for (var i = 0; i < pages.Count; i++)
            {
                var start = pages[i];
                while (i + 1 < pages.Count && pages[i + 1] == pages[i] + 1)
                {
                    i++;
                }
                parts.Add(start == pages[i] ? start.ToString() : start + "-" + pages[i]);
            }
            return string.Join(", ", parts);
        }

        /// <summary>Reads a whole thread, ignoring any stored state.</summary>
        public async Task<ThreadAnalyzeResult> AnalyzeThread(string url, string? prefix)
        {
            var pages = 1;
            var latestPost = DateTime.UnixEpoch;
            var collectedTeams = new List<Team>();
            try
            {
                for (var pageCount = 1; pageCount <= pages; pageCount++)
                {
                    var pageUrl = SmogonPages.PageUrl(url, pageCount);
                    var site = await GetPageAsync(pageUrl).ConfigureAwait(false);
                    if (pageCount == 1)
                    {
                        pages = SmogonPages.GetNumberOfPages(site);
                    }

                    var posts = await ParsePageAsync(url, pageCount, site, prefix, collectedTeams).ConfigureAwait(false);
                    latestPost = posts[^1].Date;
                }
            }
            catch (HttpRequestException e)
            {
                Console.WriteLine("HttpRequestException at: " + url);
                Console.WriteLine(e.Message);
            }

            return new ThreadAnalyzeResult()
            {
                CollectedTeams = collectedTeams,
                LastPost = latestPost,
                NumberOfPages = pages,
            };
        }

        internal async Task<PageCrawlState> AnalyzePageAsync(string url, int pageCount, string site, string? prefix, DateTime fetchedAt)
        {
            var teams = new List<Team>();
            var posts = await ParsePageAsync(url, pageCount, site, prefix, teams).ConfigureAwait(false);
            return new PageCrawlState
            {
                Teams = teams,
                NewestPostDate = posts.Max(post => post.Date),
                FetchedAt = fetchedAt,
                ParserVersion = ParserVersion,
            };
        }

        /// <summary>Adds the teams of a page's posts; returns the posts.</summary>
        private async Task<IReadOnlyList<ThreadPost>> ParsePageAsync(string url, int pageCount, string site, string? prefix, ICollection<Team> collectedTeams)
        {
            var posts = SmogonPages.ReadPosts(site, SmogonPages.PageUrl(url, pageCount));
            foreach (var post in posts)
            {
                var postUrl = url + "page-" + pageCount + "#post-" + post.Id;
                foreach (var team in await FindTeamsAsync(post.Text).ConfigureAwait(false))
                {
                    AddTeam(team, post, postUrl, prefix, collectedTeams);
                }
            }
            return posts;
        }

        private Task<string> GetPageAsync(string url) => _httpClient.GetStringAsync(url);

        /// <summary>The teams in a post's text: pastes, Showdown teams and blocks, or if it has none, teams typed into it.</summary>
        private async Task<List<string>> FindTeamsAsync(string text)
        {
            var teams = new List<string>();
            var lineDataHandler = new LineDataHandler();
            var links = new HashSet<string>();
            foreach (var line in text.Split('\n'))
            {
                HandleBlockLine(teams, line, lineDataHandler);
                // Since 2026-12-14, the links of linked images side by side are in one line. One team often has a link per Pokémon.
                foreach (var link in PasteLinkRegex().Matches(line).Select(match => match.Value).Where(links.Add))
                {
                    if (await GetPastedTeamAsync(link).ConfigureAwait(false) is { } team)
                    {
                        teams.Add(team);
                    }
                }
                foreach (var (teamId, password) in ShowdownTeams.FindLinks(line).Where(link => links.Add(ShowdownTeams.ApiUrl(link.Id, link.Password))))
                {
                    var team = await GetShowdownTeamAsync(teamId, password).ConfigureAwait(false);
                    if (IsTeam(team))
                    {
                        teams.Add(team);
                    }
                }
            }
            if (teams.Count == 0 && PostTextTeams.MayHaveSets(text))
            {
                // Written into the post, as before code blocks and pastes
                var names = await _showdownNames.Value.ConfigureAwait(false);
                teams.AddRange(PostTextTeams.Find(text, names));
            }
            return teams;
        }

        /// <summary>Adds a team of a post, or each team of a paste with several ("=== [gen9ou] Title ===").</summary>
        private static void AddTeam(string team, ThreadPost post, string postUrl, string? prefix, ICollection<Team> collectedTeams)
        {
            var tmpTeam = team;
            var moreTeams = false;
            while (tmpTeam.Contains("==="))
            {
                moreTeams = true;
                var eqIndex = tmpTeam.IndexOf("===");
                var teamLine = tmpTeam[(eqIndex + 3)..].TrimStart();
                if (!teamLine.Contains('\n'))
                {
                    break;
                }
                var newlineIndex = teamLine.IndexOf("\n");
                teamLine = teamLine[..newlineIndex];

                string? teamTier = null;
                if (teamLine.Contains('[') && teamLine.Contains(']'))
                {
                    var bracketStart = teamLine.IndexOf("[") + 1;
                    var bracketEnd = teamLine.IndexOf("]");
                    teamTier = teamLine[bracketStart..bracketEnd];
                    teamLine = teamLine[(bracketEnd + 1)..];
                }

                if (!teamLine.Contains("==="))
                {
                    break;
                }

                var teamTitle = teamLine[..teamLine.IndexOf("===")].Trim();

                var fullTempTeam = tmpTeam[(eqIndex + 3)..];
                var fullNewlineIndex = fullTempTeam.IndexOf("\n");
                if (fullNewlineIndex != -1)
                {
                    fullTempTeam = fullTempTeam[(fullNewlineIndex + 1)..];
                }

                var endIndex = fullTempTeam.IndexOf("===");
                if (endIndex != -1)
                {
                    fullTempTeam = fullTempTeam[..endIndex];
                }

                var teamObject = new Team(fullTempTeam, post.Likes, post.Date, postUrl, post.Author, prefix)
                {
                    TeamTier = teamTier,
                    TeamTitle = teamTitle
                };
                collectedTeams.Add(teamObject);

                tmpTeam = tmpTeam[(eqIndex + 3)..];
                var nextNewline = tmpTeam.IndexOf("\n");
                if (nextNewline != -1)
                {
                    tmpTeam = tmpTeam[(nextNewline + 1)..];
                }

                var nextEq = tmpTeam.IndexOf("===");
                if (nextEq != -1)
                {
                    tmpTeam = tmpTeam[nextEq..];
                }
            }
            if (!moreTeams)
            {
                var teamObject = new Team(team, post.Likes, post.Date, postUrl, post.Author, prefix);
                collectedTeams.Add(teamObject);
            }
        }

        /// <summary>Collects the text of a block (spoiler, quote) and adds it if it is a team.</summary>
        private void HandleBlockLine(ICollection<string> currentTeams, string line, LineDataHandler lineDataHandler)
        {
            if (line.Contains("<div class=\"bbCodeBlock-content\">") || (line.Contains("</summary><div>") && !line.Contains("</details>")))
            {
                // Since 2026-11-24 a spoiler is <details><summary title="…">Title</summary><div>…</div></details>
                lineDataHandler.BlockStarted = true;
                var marker = line.Contains("</summary><div>") ? "</summary><div>" : "<div class=\"bbCodeBlock-content\">";
                // The last one of nested spoilers. A sprite above the first Pokémon is in the same line.
                var blockStart = line.LastIndexOf(marker) + marker.Length;
                var temp = RemoveHtml(line[blockStart..]).TrimStart();
                if (temp != "")
                {
                    if (lineDataHandler.BlockTextBuilder == null)
                        lineDataHandler.BlockTextBuilder = new StringBuilder();
                    lineDataHandler.BlockTextBuilder.Append(temp).Append('\n');
                }
            }
            else if (lineDataHandler.BlockStarted && (line.Contains("</details>") || (line.Trim().Replace("\t", "").Contains("</div>") && lineDataHandler.LastLine.Trim().Replace("\t", "").Contains("</div>")) || line.Contains("</div></div>")))
            {
                lineDataHandler.BlockStarted = false;
                if (line.Contains("</details>"))
                {
                    // Its last line: "- Scald</div></details>"
                    (lineDataHandler.BlockTextBuilder ??= new StringBuilder()).Append(RemoveHtml(line[..line.IndexOf("</details>")])).Append('\n');
                }
                var blockTextStr = (lineDataHandler.BlockTextBuilder?.ToString() ?? "").Replace("\t", "");
                if (IsTeam(blockTextStr))
                {
                    currentTeams.Add(blockTextStr);
                }
                lineDataHandler.BlockTextBuilder?.Clear();
            }
            else if (lineDataHandler.BlockStarted && !line.Contains(" -- "))
            {
                var temp = RemoveHtml(line);
                // Empty lines separate the Pokémon; a line with nothing but a sprite or an image is none of them.
                if (temp.Trim() != "" || !line.Trim().StartsWith("<") || line.StartsWith("<br />"))
                {
                    (lineDataHandler.BlockTextBuilder ??= new StringBuilder()).Append(temp).Append('\n');
                }
            }
            lineDataHandler.LastLine = line;
        }

        /// <summary>A team of Showdown's team site, stored like a paste. Its data files are only loaded for the first such team.</summary>
        private async Task<string> GetShowdownTeamAsync(string teamId, string? password)
        {
            var apiUrl = ShowdownTeams.ApiUrl(teamId, password);
            var cached = _store.GetPaste(apiUrl);
            if (cached != null)
            {
                return cached;
            }
            var names = await _showdownNames.Value.ConfigureAwait(false);
            return await GetPasteAsync(apiUrl, response => ShowdownTeams.FromApiResponse(response, names)).ConfigureAwait(false);
        }

        [GeneratedRegex(@"(?:pokepast\.es|pastebin\.com|hastebin\.com)/[^ ""<]+")]
        private static partial Regex PasteLinkRegex();

        // A sprite goes with its name (":garchomp:"). A nickname can start like a tag: "<3 (Heatran)".
        [GeneratedRegex(@"<(span|mini-sprite) class='smilie\b[^>]*>.*?</\1>|</?[a-z][^>]*>", RegexOptions.Singleline)]
        private static partial Regex HtmlRegex();

        private static string RemoveHtml(string text) => HtmlRegex().Replace(text, "");

        /// <summary>The team of a paste link (without "https://"), null if it has none.</summary>
        private async Task<string?> GetPastedTeamAsync(string link)
        {
            if (!link.StartsWith("pokepast.es/"))
            {
                return await GetTeamFromBinner(link, link[..link.IndexOf('/')]).ConfigureAwait(false);
            }
            if (link.Contains("/img/"))
            {
                return null;
            }
            var team = await GetTeamFromPokepasteURL("https://" + link).ConfigureAwait(false);
            return IsTeam(team) ? team : null;
        }

        private async Task<string?> GetTeamFromBinner(string pasteUrl, string urlRoot)
        {
            if (pasteUrl.Contains("/raw/"))
            {
                pasteUrl = "https://" + pasteUrl;
            }
            else
            {
                pasteUrl = "https://" + urlRoot + "/raw/" + pasteUrl[(pasteUrl.IndexOf("/") + 1)..];
            }
            var pasteString = await GetTeamFromBinURL(pasteUrl).ConfigureAwait(false);
            if (IsTeam(pasteString))
            {
                var blackListed = false;
                foreach (var urlPart in Common.HardCodedBlacklistedPastes)
                {
                    if (pasteUrl.Contains(urlPart))
                    {
                        blackListed = true;
                    }
                }
                if (!blackListed)
                {
                    return pasteString;
                }
            }
            return null;
        }

        [GeneratedRegex("<.*?>")]
        private static partial Regex HtmlRemoverGenerated();
        private readonly Regex htmlRemoverRegex = HtmlRemoverGenerated();

        private Task<string> GetTeamFromPokepasteURL(string pasteUrl) => GetPasteAsync(pasteUrl, ExtractPokepasteTeam);

        private Task<string> GetTeamFromBinURL(string pasteUrl) => GetPasteAsync(pasteUrl, site => htmlRemoverRegex.Replace(site, string.Empty));

        /// <summary>
        /// Pastes hardly ever change, so each one is fetched only once. Only team texts are kept;
        /// "" marks a paste without team. Failed requests are not stored and get retried in a later run.
        /// </summary>
        private Task<string> GetPasteAsync(string pasteUrl, Func<string, string> extractText)
        {
            var cached = _store.GetPaste(pasteUrl);
            if (cached != null)
            {
                return Task.FromResult(cached);
            }
            // Pages are parsed side by side: a paste quoted on the next page may still be on its way.
            return _pastesInFlight.GetOrAdd(pasteUrl, url => new Lazy<Task<string>>(() => FetchPasteAsync(url, extractText))).Value;
        }

        private async Task<string> FetchPasteAsync(string pasteUrl, Func<string, string> extractText)
        {
            try
            {
                return await FetchAndStorePasteAsync(pasteUrl, extractText).ConfigureAwait(false);
            }
            finally
            {
                _pastesInFlight.TryRemove(pasteUrl, out _);
            }
        }

        private async Task<string> FetchAndStorePasteAsync(string pasteUrl, Func<string, string> extractText)
        {
            string site;
            try
            {
                site = await _httpClient.GetStringAsync(pasteUrl).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                if (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    _store.SetPaste(pasteUrl, "");
                }
                return "";
            }

            var text = extractText(site);
            _store.SetPaste(pasteUrl, IsTeam(text) ? text : "");
            return text;
        }

        private string ExtractPokepasteTeam(string site)
        {
            var team = new StringBuilder();
            var addLines = false;

            foreach (var line in site.Split('\n'))
            {
                if (line.Contains("<pre>"))
                {
                    addLines = true;
                }
                else if (line.Contains("</pre>"))
                {
                    addLines = false;
                }
                if (addLines)
                {
                    team.Append(line).Append('\n');
                }
            }

            return htmlRemoverRegex.Replace(team.ToString(), string.Empty);
        }

        private readonly Regex doubleRowRegex = new(@"\n\n");

        private bool IsTeam(string blockText)
        {
            var split = doubleRowRegex.Split(blockText.Replace("\r", ""));
            var countFullMoves = 0;
            foreach (var mon in split)
            {
                if (CountOccurences(mon, "\n- ") >= 4)
                {
                    countFullMoves++;
                }
            }
            return countFullMoves >= 6 || (CountOccurences(blockText, "EVs: ") >= 6 && CountOccurences(blockText, "Nature") >= 6 && CountOccurences(blockText, "Ability: ") >= 6);
        }

        private static int CountOccurences(string haystack, string needle)
        {
            return (haystack.Length - haystack.Replace(needle, "").Length) / needle.Length;
        }
    }
}
