#nullable enable
using Microsoft.Extensions.Caching.Distributed;
using Newtonsoft.Json;
using NUnit.Framework;
using SmogonTeamCrawler.Core.Collector;
using SmogonTeamCrawler.Core.Data;
using SmogonTeamCrawler.Core.Util;
using SmogonTeamCrawler.Tests.Fakes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SmogonTeamCrawler.Tests
{
    [TestFixture]
    public class IncrementalCrawlTests
    {
        private const string ForumUrl = "https://www.smogon.com/forums/forums/overused.726/";
        private const string Tier = "gen9OverUsed";
        private static readonly DateTime Old = new(2020, 5, 1, 13, 37, 0);

        private FakeHttpHandler _http = null!;
        private IDistributedCache _cache = null!;
        private FakeForum _forum = null!;
        private FakeThread _sticky = null!;
        private FakeThread _b = null!;
        private FakeThread _c = null!;
        private FakeThread _d = null!;

        [TearDown]
        public void TearDown() => _http.Dispose();

        [SetUp]
        public void SetUp()
        {
            _http = new FakeHttpHandler();
            _cache = new InMemoryDistributedCache();
            _forum = new FakeForum(ForumUrl) { ThreadsPerPage = 2 };
            _sticky = _forum.AddThread(1, sticky: true).AddPage(new FakePost(11, Old.AddHours(5), "A1"));
            _b = _forum.AddThread(2)
                .AddPage(new FakePost(21, Old.AddHours(1), "B1"))
                .AddPage(new FakePost(22, Old.AddHours(4), "B2"));
            _c = _forum.AddThread(3).AddPage(new FakePost(31, Old.AddHours(3), "C1"));
            _d = _forum.AddThread(4).AddPage(new FakePost(41, Old.AddHours(2)));
        }

        private async Task<List<Team>> Crawl(CollectorOptions? options = null, Action? afterPublish = null)
        {
            _forum.Publish(_http);
            afterPublish?.Invoke();
            _http.Requests.Clear();
            options ??= new CollectorOptions();
            // The listing walk; SearchCrawlTests covers the search.
            options.UseSearch = false;
            options.HttpClient = new HttpClient(_http);
            var collected = await new TeamCollector(_cache, options)
                .Collect(new Dictionary<string, string> { [Tier] = ForumUrl }, false);
            return collected.TryGetValue(Tier, out var teams) ? teams.ToList() : new List<Team>();
        }

        /// <summary>The tag of each team ("MonB2x1 @ ..." is "B2"), sorted.</summary>
        private static string[] Tags(IEnumerable<Team> teams) => teams
            .Select(t => t.TeamString.TrimStart())
            .Select(text => text[3..text.IndexOf('x')])
            .OrderBy(tag => tag, StringComparer.Ordinal)
            .ToArray();

        [Test]
        public async Task FirstRun_ReadsAllPages_WithoutPage1Suffix()
        {
            var teams = await Crawl();

            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
            Assert.That(_http.Requests, Is.EquivalentTo(new[]
            {
                ForumUrl, ForumUrl + "page-2",
                _sticky.Url, _b.Url, _b.Url + "page-2", _c.Url, _d.Url,
            }));
            Assert.That(_http.Requests, Has.None.Contains("page-1"));
            Assert.That(teams.Single(t => t.TeamString.StartsWith("MonB2")).URL, Is.EqualTo(_b.Url + "page-2#post-22"));
        }

        [Test]
        public async Task ForumWithoutKnownThreads_IsWalkedInFull()
        {
            await Crawl();
            // As the run of 2026-11-26 left the walked forums: no threads, which are still stored
            var key = "stc:v3:forum:" + ForumUrl;
            var forum = JsonConvert.DeserializeObject<ForumCrawlState>(_cache.GetString(key)!)!;
            forum.Threads.Clear();
            _cache.SetString(key, JsonConvert.SerializeObject(forum));

            var teams = await Crawl();

            // Both listing pages; the threads did not change and are not read
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, ForumUrl + "page-2" }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [TestCase(SmogonHtml.PostTag)]
        [TestCase(SmogonHtml.PostTagBefore2026)]
        public async Task Posts_AreRead_InTheMarkupSinceAndBeforeNovember2026(string postTag)
        {
            _forum.PostTag = postTag;

            var teams = await Crawl();

            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
            var b2 = teams.Single(t => t.TeamString.StartsWith("MonB2"));
            Assert.That(b2.URL, Is.EqualTo(_b.Url + "page-2#post-22"));
            Assert.That(b2.PostedBy, Is.EqualTo("Tester"));
            Assert.That(b2.PostDate, Is.EqualTo(SmogonHtml.DisplayTime(Old.AddHours(4))));
        }

        [Test]
        public async Task Posts_AreRead_InTheMarkupUntil2026_11_23()
        {
            var teams = await Crawl(afterPublish: () =>
            {
                foreach (var thread in _forum.Threads)
                {
                    for (var page = 1; page <= thread.Pages.Count; page++)
                    {
                        var html = SmogonHtml.ThreadPage(thread, page)
                            .Replace("<details><summary title=\"Click to reveal or hide spoiler\">Spoiler</summary><div>", "<div class=\"bbCodeBlock bbCodeBlock--spoiler\">\n<div class=\"bbCodeBlock-content\">")
                            .Replace("</div></details>", "</div>\n</div>");
                        // The author on the article tag, the date with data-date (both until 2026-11-25)
                        html = Regex.Replace(html, "\tid=\"js-post-(\\d+)\" itemscope[^\n]*\n\t\t\t<h4 class=\"message-name\">.*?<span itemprop=\"name\">([^<]*)</span>.*?</h4>",
                            "\tdata-author=\"$2\"\n\t\tdata-content=\"post-$1\"\n\t\tid=\"js-post-$1\">");
                        foreach (var post in thread.Pages[page - 1])
                        {
                            html = html.Replace(SmogonHtml.Time("", post.Date), SmogonHtml.TimeUntil2026_11_25("", post.Date));
                        }
                        Assert.That(html, Does.Not.Contain("message-name").And.Not.Contain("<dynamic-time"));
                        _http.Html(SmogonHtml.PageUrl(thread.Url, page), html);
                    }
                }
            });

            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
            var b2 = teams.Single(t => t.TeamString.StartsWith("MonB2"));
            Assert.That(b2.URL, Is.EqualTo(_b.Url + "page-2#post-22"));
            Assert.That(b2.PostedBy, Is.EqualTo("Tester"));
            Assert.That(b2.PostDate, Is.EqualTo(SmogonHtml.DisplayTime(Old.AddHours(4))));
        }

        [Test]
        public async Task SecondRun_WithoutChanges_ReadsOnlyTheFirstListingPage()
        {
            await Crawl();
            var teams = await Crawl();

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task NewPost_ReadsOnlyTheLastKnownAndTheNewPages()
        {
            await Crawl();
            _b.AddPage(new FakePost(23, Old.AddDays(10), "B3"));

            var teams = await Crawl();

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, _b.Url + "page-2", _b.Url + "page-3" }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "B3", "C1" }));
        }

        [Test]
        public async Task NewPost_OnAnOlderListingPage_IsFoundBecauseTheThreadMovesToTheTop()
        {
            await Crawl();
            _d.Pages[0].Add(new FakePost(42, Old.AddDays(10), "D2"));

            var teams = await Crawl();

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, _d.Url }));
            Assert.That(Tags(teams), Does.Contain("D2"));
        }

        [Test]
        public async Task NewPost_AlsoRereadsPagesWithRecentPosts()
        {
            var now = DateTime.Now;
            var recent = _forum.AddThread(5)
                .AddPage(new FakePost(51, now.AddDays(-3), "R1"))
                .AddPage(new FakePost(52, now.AddDays(-2), "R2"));
            await Crawl();
            recent.Pages[1].Add(new FakePost(53, now.AddHours(-1), "R3"));

            await Crawl();

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, recent.Url, recent.Url + "page-2" }));
        }

        [Test]
        public async Task NewPost_WithRecentRefreshTurnedOff_ReadsOnlyTheLastPage()
        {
            var now = DateTime.Now;
            var recent = _forum.AddThread(5)
                .AddPage(new FakePost(51, now.AddDays(-3), "R1"))
                .AddPage(new FakePost(52, now.AddDays(-2), "R2"));
            await Crawl();
            recent.Pages[1].Add(new FakePost(53, now.AddHours(-1), "R3"));

            await Crawl(new CollectorOptions { RecentPageRefreshWindow = TimeSpan.Zero });

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, recent.Url + "page-2" }));
        }

        [Test]
        public async Task ThreadWithDeletedPosts_DropsPagesThatNoLongerExist()
        {
            _b.AddPage(new FakePost(23, Old.AddHours(4).AddMinutes(30), "B3"));
            await Crawl();
            _b.Pages.RemoveAt(2);
            _b.Pages[1].Add(new FakePost(24, Old.AddDays(10)));

            var teams = await Crawl();

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, _b.Url + "page-2" }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task BotCheck_StopsTheCrawl_AndKeepsTheStoredState()
        {
            await Crawl();
            _b.AddPage(new FakePost(23, Old.AddDays(10), "B3"));

            await Assert.ThrowsAsync<SmogonAccessBlockedException>(() =>
                Crawl(afterPublish: () => _http.Html(_b.Url + "page-2", SmogonHtml.BotCheck)));

            // The interrupted thread still counts as changed and is read again in full once access works.
            var teams = await Crawl();
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, _b.Url + "page-2", _b.Url + "page-3" }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "B3", "C1" }));
        }

        [TestCase("author")]
        [TestCase("date")]
        public async Task PostWhoseAuthorOrDateCannotBeRead_SkipsTheThread_AndKeepsTheStoredPage(string unreadable)
        {
            await Crawl();
            var b2 = _b.Pages[1][0];
            _b.AddPage(new FakePost(23, Old.AddDays(10), "B3"));
            // A post whose author or date the parser does not find, as the posts of 2026-11-26 for the parser before
            var page = SmogonHtml.ThreadPage(_b, 2);
            page = unreadable == "author"
                ? Regex.Replace(page, "\t\t\t<h4 class=\"message-name\">.*</h4>\n", "")
                : page.Replace($" timestamp=\"{SmogonHtml.Timestamp(b2.Date)}\"", "");
            Assert.That(page, Is.Not.EqualTo(SmogonHtml.ThreadPage(_b, 2)));

            var teams = await Crawl(afterPublish: () => _http.Html(_b.Url + "page-2", page));

            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
            var stored = JsonConvert.DeserializeObject<ThreadCrawlState>(_cache.GetString("stc:v3:thread:2")!)!;
            Assert.That(stored.Pages[2].Teams.Select(team => (team.PostedBy, team.PostDate)), Is.EqualTo(new[] { ("Tester", SmogonHtml.DisplayTime(Old.AddHours(4))) }));
            teams = await Crawl();
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "B3", "C1" }));
        }

        [Test]
        public async Task BotCheck_OnTheListing_StopsTheCrawl()
        {
            await Assert.ThrowsAsync<SmogonAccessBlockedException>(() =>
                Crawl(afterPublish: () => _http.Html(ForumUrl, SmogonHtml.BotCheck)));
        }

        [Test]
        public async Task UnexpectedListingMarkup_StopsTheCrawl()
        {
            await Assert.ThrowsAsync<UnexpectedPageException>(() =>
                Crawl(afterPublish: () => _http.Html(ForumUrl, "<html><body>Maintenance</body></html>")));
        }

        [Test]
        public async Task EmptyForum_DoesNotStopTheCrawl_AndIsWalkedInFullOnceItHasThreads()
        {
            var teams = await Crawl(afterPublish: () => _http.Html(ForumUrl, SavedPages.EmptyForumListing));

            Assert.That(teams, Is.Empty);
            Assert.That(Tags(await Crawl()), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task EmptyForum_KeepsTheKnownThreads()
        {
            await Crawl();

            var teams = await Crawl(afterPublish: () => _http.Html(ForumUrl, SmogonHtml.Minified(SavedPages.EmptyForumListing)));

            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task EmptyListing_AfterTheFirstPage_StopsTheCrawl()
        {
            await Assert.ThrowsAsync<UnexpectedPageException>(() =>
                Crawl(afterPublish: () => _http.Html(ForumUrl + "page-2", SavedPages.EmptyForumListing)));
        }

        [Test]
        public async Task ListingWithoutAReadableThread_StopsTheCrawl_AndKeepsTheKnownThreads()
        {
            await Crawl();
            // The listing of 2026-11-26 with a date the parser cannot read, as for the parser before it
            var unreadable = SavedPages.ForumListing.Replace("<dynamic-time timestamp=", "<dynamic-time ts=");

            var stop = await Assert.ThrowsAsync<UnexpectedPageException>(() => Crawl(afterPublish: () => _http.Html(ForumUrl, unreadable)));

            Assert.That(stop!.Url, Is.EqualTo(ForumUrl));
            var teams = await Crawl();
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task UnexpectedThreadPage_SkipsOnlyThatThread_AndRetriesItNextRun()
        {
            var teams = await Crawl(afterPublish: () => _http.Html(_c.Url, "<html><body>Something else</body></html>"));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2" }));

            teams = await Crawl();
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, _c.Url }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task UnexpectedThreadPage_BeyondWhereTheListingStops_IsRetriedNextRun()
        {
            // D is on listing page 2, which the second run does not read.
            var teams = await Crawl(afterPublish: () => _http.Html(_d.Url, "<html><body>Something else</body></html>"));
            Assert.That(_http.Requests, Does.Contain(_d.Url));

            _d.Pages[0].Add(new FakePost(42, Old.AddHours(2).AddMinutes(1), "D2"));
            teams = await Crawl();

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, _d.Url }));
            Assert.That(Tags(teams), Does.Contain("D2"));

            await Crawl();
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl }));
        }

        [Test]
        public async Task ThreadPageWhosePostsCannotBeRead_IsSkipped_AndKeepsItsTeams()
        {
            await Crawl();
            _b.Pages[1].Add(new FakePost(23, Old.AddHours(6), "B3"));

            // Posts without their end: stored, page 2 would lose its teams.
            var teams = await Crawl(afterPublish: () => _http.Html(SmogonHtml.PageUrl(_b.Url, 2), SmogonHtml.ThreadPage(_b, 2).Replace("\n\t</article>", "")));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));

            teams = await Crawl();
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "B3", "C1" }));
        }

        [Test]
        public async Task ManyUnexpectedThreadPagesInARow_StopTheCrawl()
        {
            for (var id = 100; id < 105; id++)
            {
                _forum.AddThread(id).AddPage(new FakePost(id * 10, Old.AddDays(1)));
            }

            await Assert.ThrowsAsync<UnexpectedPageException>(() => Crawl(afterPublish: () =>
            {
                for (var id = 100; id < 105; id++)
                {
                    _http.Html(SmogonHtml.ThreadUrl(id), "<html><body>Something else</body></html>");
                }
            }));
        }

        private void FailToLoad(string url, string how)
        {
            if (how == "server error")
            {
                _http.Status(url, System.Net.HttpStatusCode.InternalServerError);
            }
            else
            {
                _http.Fail(url, () => how == "timeout"
                    ? new TaskCanceledException("The operation was canceled.")
                    : new HttpRequestException("The browser could not read the page " + url));
            }
        }

        [TestCase("server error")]
        [TestCase("browser")]
        [TestCase("timeout")]
        public async Task ThreadPageThatCannotBeLoaded_SkipsOnlyThatThread_AndRetriesItNextRun(string how)
        {
            var teams = await Crawl(afterPublish: () => FailToLoad(_c.Url, how));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2" }));

            teams = await Crawl();
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, _c.Url }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task ManyThreadPagesThatCannotBeLoadedInARow_StopTheCrawl()
        {
            for (var id = 100; id < 105; id++)
            {
                _forum.AddThread(id).AddPage(new FakePost(id * 10, Old.AddDays(1)));
            }

            await Assert.ThrowsAsync<HttpRequestException>(() => Crawl(afterPublish: () =>
            {
                for (var id = 100; id < 105; id++)
                {
                    FailToLoad(SmogonHtml.ThreadUrl(id), "browser");
                }
            }));
        }

        [Test]
        public async Task FullRefresh_ReadsEverythingAgain()
        {
            await Crawl();
            await Crawl(new CollectorOptions { FullRefresh = true });

            Assert.That(_http.Requests, Has.Count.EqualTo(7));
        }

        [Test]
        public async Task Paste_IsFetchedOnlyOnce()
        {
            const string pasteUrl = "https://pokepast.es/abcdef123456";
            var withPaste = _forum.AddThread(6).AddPage(new FakePost(61, Old.AddHours(6), "P1", pasteUrl));
            await Crawl();
            Assert.That(_http.Requests, Does.Contain(pasteUrl));

            withPaste.Pages[0].Add(new FakePost(62, Old.AddDays(10)));
            var teams = await Crawl();

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, withPaste.Url }));
            Assert.That(Tags(teams), Does.Contain("P1"));
        }

        [Test]
        public async Task Pastes_AreFetchedWhileTheNextPageIsRead()
        {
            const string pasteUrl = "https://pokepast.es/0123456789abcdef";
            var thread = _forum.AddThread(7)
                .AddPage(new FakePost(71, Old.AddHours(6), "P7", pasteUrl))
                .AddPage(new FakePost(72, Old.AddHours(7), "Q7"));
            // The paste answers only once page 2 was requested: reading pages one after another would wait forever.
            var page2Requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _http.OnRequest = url => { if (url == thread.Url + "page-2") page2Requested.TrySetResult(); };
            _http.Hold(pasteUrl, page2Requested.Task);

            var teams = await Crawl().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(Tags(teams), Does.Contain("P7").And.Contain("Q7"));
            var state = JsonConvert.DeserializeObject<ThreadCrawlState>(_cache.GetString("stc:v3:thread:7")!)!;
            Assert.That(state.Pages[1].Teams, Has.Count.EqualTo(1), "page 1 is stored with the team of its paste");
        }

        [Test]
        public async Task PasteOnTwoPages_IsFetchedOnce_WhileStillOnItsWay()
        {
            const string pasteUrl = "https://pokepast.es/fedcba9876543210";
            var thread = _forum.AddThread(8)
                .AddPage(new FakePost(81, Old.AddHours(6), "R8", pasteUrl))
                .AddPage(new FakePost(82, Old.AddHours(7), "R8", pasteUrl));
            var page2Requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _http.OnRequest = url => { if (url == thread.Url + "page-2") page2Requested.TrySetResult(); };
            // Page 2 is parsed while the first request for the paste is still open.
            _http.Hold(pasteUrl, page2Requested.Task.ContinueWith(_ => Task.Delay(300)).Unwrap());

            var teams = await Crawl().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(_http.Requests.Count(url => url == pasteUrl), Is.EqualTo(1));
            Assert.That(Tags(teams).Count(tag => tag == "R8"), Is.EqualTo(2));
        }

        [Test]
        public async Task ShowdownTeamLink_IsCollected_AndFetchedOnlyOnce()
        {
            const string teamLink = "https://psim.us/t/2075402";
            var apiUrl = ShowdownTeams.ApiUrl("2075402", null);
            var thread = _forum.AddThread(10).AddPage(new FakePost(101, Old.AddHours(6), PasteUrl: teamLink));
            var answer = "]" + JsonConvert.SerializeObject(new { teamid = "2075402", team = ShowdownTeamsTests.PackedTeam });
            void Serve()
            {
                _http.Html(apiUrl, answer);
                _http.Html(ShowdownNames.DataUrls[2], """exports.BattleItems = {boosterenergy:{name:"Booster Energy"}};""");
            }

            var teams = await Crawl(afterPublish: Serve);

            var team = teams.Single(t => t.URL == thread.Url + "page-1#post-101");
            Assert.That(team.TeamString, Does.StartWith("Roaring Moon @ Booster Energy\n"));
            Assert.That(_http.Requests, Does.Contain(apiUrl).And.Contain(ShowdownNames.DataUrls[0]), "the data files of unknown names answer 404 and only cost nicer names");
            Assert.That(_http.Requests, Has.None.Contains("psim.us"));

            thread.Pages[0].Add(new FakePost(102, Old.AddDays(10)));
            await Crawl(afterPublish: Serve);

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, thread.Url }));
        }

        [Test]
        public async Task PrivateShowdownTeam_IsNoTeam()
        {
            var thread = _forum.AddThread(10).AddPage(new FakePost(101, Old.AddHours(6), PasteUrl: "https://psim.us/t/2075556"));

            var teams = await Crawl(afterPublish: () => _http.Html(ShowdownTeams.ApiUrl("2075556", null), """]{"team":null}"""));

            Assert.That(teams.Where(t => t.URL!.StartsWith(thread.Url)), Is.Empty);
        }

        [Test]
        public async Task MovedThread_IsOnlyCollectedInItsNewForum()
        {
            const string otherForumUrl = "https://www.smogon.com/forums/forums/gen-9-ou-archive.841/";
            var otherForum = new FakeForum(otherForumUrl);
            otherForum.AddThread(9).AddPage(new FakePost(91, Old, "Z1"));
            otherForum.Publish(_http);
            var forums = new Dictionary<string, string> { [Tier] = ForumUrl, ["gen9Gen 9 OU Archive"] = otherForumUrl };

            _forum.Publish(_http);
            var options = new CollectorOptions { HttpClient = new HttpClient(_http), UseSearch = false };
            await new TeamCollector(_cache, options).Collect(forums, false);

            _forum.Threads.Remove(_c);
            otherForum.Threads.Add(_c);
            _forum.Publish(_http);
            otherForum.Publish(_http);
            var collected = await new TeamCollector(_cache, options).Collect(forums, false);

            Assert.That(Tags(collected[Tier]), Is.EqualTo(new[] { "A1", "B1", "B2" }));
            Assert.That(Tags(collected["gen9Gen 9 OU Archive"]), Is.EqualTo(new[] { "C1", "Z1" }));
        }

        private const string ArchiveUrl = "https://www.smogon.com/forums/forums/gen-9-ou-archive.841/";
        private const string ArchiveTier = "gen9Gen 9 OU Archive";

        private Task<IDictionary<string, ICollection<Team>>> CrawlWith(FakeForum archive, CollectorOptions? options = null)
        {
            _forum.Publish(_http);
            archive.Publish(_http);
            _http.Requests.Clear();
            options ??= new CollectorOptions();
            options.UseSearch = false;
            options.HttpClient = new HttpClient(_http);
            return new TeamCollector(_cache, options).Collect(new Dictionary<string, string> { [Tier] = ForumUrl, [ArchiveTier] = ArchiveUrl }, false);
        }

        /// <summary>
        /// Thread C leaves the first forum after a run. The archive has four listing pages, of which the next run reads the
        /// first one: everything after it is newer than C.
        /// </summary>
        private async Task<FakeForum> CrawlBeforeThreadCLeaves()
        {
            _forum.ThreadsPerPage = 40;
            var archive = new FakeForum(ArchiveUrl) { ThreadsPerPage = 2 };
            for (var id = 90; id < 96; id++)
            {
                archive.AddThread(id).AddPage(new FakePost(id * 10, Old.AddDays(id), "Z" + id));
            }
            await CrawlWith(archive);
            _forum.Threads.Remove(_c);
            return archive;
        }

        [Test]
        public async Task MovedThread_BehindTheReadPartOfTheNewListing_IsFoundThroughItsPage()
        {
            var archive = await CrawlBeforeThreadCLeaves();
            archive.Threads.Add(_c);

            var collected = await CrawlWith(archive);

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, ArchiveUrl, _c.Url }));
            Assert.That(Tags(collected[Tier]), Is.EqualTo(new[] { "A1", "B1", "B2" }));
            Assert.That(Tags(collected[ArchiveTier]), Is.EqualTo(new[] { "C1", "Z90", "Z91", "Z92", "Z93", "Z94", "Z95" }));

            collected = await CrawlWith(archive);

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, ArchiveUrl }));
            Assert.That(Tags(collected[ArchiveTier]), Does.Contain("C1"));
        }

        [TestCase("deleted")]
        [TestCase("merged")]
        [TestCase("in a forum that is not crawled")]
        public async Task ThreadThatLeftTheCrawledForums_DropsOut(string how)
        {
            var archive = await CrawlBeforeThreadCLeaves();
            if (how == "deleted")
            {
                _http.Status(_c.Url, System.Net.HttpStatusCode.NotFound);
            }
            else
            {
                _http.Html(_c.Url, how == "merged" ? SmogonHtml.ThreadPage(_b, 1) : SmogonHtml.ThreadPage(_c, 1, forumPath: "/forums/forums/elsewhere.999/"));
            }

            var collected = await CrawlWith(archive);

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, ArchiveUrl, _c.Url }));
            Assert.That(Tags(collected.Values.SelectMany(teams => teams)), Does.Not.Contain("C1"));
            await CrawlWith(archive, new CollectorOptions { CacheKeys = CacheKeys() });
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, ArchiveUrl }), "it is not looked for again");
        }

        [TestCase("a server error")]
        [TestCase("no breadcrumbs")]
        public async Task MovedThread_WhosePageCannotBeRead_StaysUntilItIsFound(string why)
        {
            var archive = await CrawlBeforeThreadCLeaves();
            if (why == "a server error")
            {
                _http.Status(_c.Url, System.Net.HttpStatusCode.InternalServerError);
            }
            else
            {
                _http.Html(_c.Url, SmogonHtml.ThreadPage(_c, 1).Replace("p-breadcrumbs", "breadcrumbs"));
            }
            Assert.That(Tags((await CrawlWith(archive))[Tier]), Does.Contain("C1"));

            archive.Threads.Add(_c);
            var collected = await CrawlWith(archive);

            Assert.That(Tags(collected[Tier]), Does.Not.Contain("C1"));
            Assert.That(Tags(collected[ArchiveTier]), Does.Contain("C1"));
        }

        [Test]
        public async Task ThreadThatNoForumLists_IsFoundAgain()
        {
            // As the runs until 3.2.2 left a moved thread
            var archive = await CrawlBeforeThreadCLeaves();
            archive.Threads.Add(_c);
            var store = new CrawlStateStore(_cache);
            var forum = store.GetForum(ForumUrl)!;
            forum.Threads.Remove(_c.Id);
            store.SetForum(ForumUrl, forum);

            var collected = await CrawlWith(archive, new CollectorOptions { CacheKeys = CacheKeys() });

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl, ArchiveUrl, _c.Url }));
            Assert.That(Tags(collected[ArchiveTier]), Does.Contain("C1"));
            Assert.That(store.FindUnlistedThreads(CacheKeys()), Is.Empty);
        }

        private List<string> CacheKeys() =>
            [.. new[] { ForumUrl, ArchiveUrl }.Select(url => "stc:v3:forum:" + url), .. Enumerable.Range(1, 99).Select(id => "stc:v3:thread:" + id), "stc:v3:paste:x"];

        [Test]
        public async Task MovedThread_BetweenRegularAndRmtForums_IsCollectedOnce_WithItsPrefix()
        {
            // The two kinds of forums are collected one after the other.
            var archive = await CrawlBeforeThreadCLeaves();
            archive.Threads.Add(_c);
            _c.Prefix = "SV UU";

            async Task<(string[] Regular, IDictionary<string, ICollection<Team>> Rmt)> CrawlBoth()
            {
                _forum.Publish(_http);
                archive.Publish(_http);
                var collector = new TeamCollector(_cache, new CollectorOptions { UseSearch = false, HttpClient = new HttpClient(_http) });
                var regular = await collector.Collect(new Dictionary<string, string> { [Tier] = ForumUrl }, false);
                return (Tags(regular[Tier]), await collector.Collect(new Dictionary<string, string> { ["RMT"] = ArchiveUrl }, true));
            }

            var (regular, rmt) = await CrawlBoth();
            Assert.That(regular, Is.EqualTo(new[] { "A1", "B1", "B2" }));
            Assert.That(Tags(rmt["SV UU"]), Is.EqualTo(new[] { "C1" }));

            // And back, when the regular forums are done already
            archive.Threads.Clear();
            archive.AddThread(97).AddPage(new FakePost(970, Old.AddDays(97), "Z97"));
            _forum.ThreadsPerPage = 2;
            _forum.AddThread(5).AddPage(new FakePost(51, Old.AddHours(6), "E1"));
            _forum.Threads.Add(_c);
            (regular, rmt) = await CrawlBoth();
            Assert.That(regular, Does.Contain("E1").And.Not.Contain("C1"));
            Assert.That(Tags(rmt[Tier]), Is.EqualTo(new[] { "C1" }));
        }

        [Test]
        public async Task RmtForum_GroupsTeamsByThreadPrefix()
        {
            _forum.Threads.Clear();
            _forum.AddThread(7, prefix: "SV OU").AddPage(new FakePost(71, Old, "OU1"));
            _forum.AddThread(8, prefix: "SV UU").AddPage(new FakePost(81, Old, "UU1"));
            _forum.Publish(_http);

            var collected = await new TeamCollector(_cache, new CollectorOptions { HttpClient = new HttpClient(_http), UseSearch = false })
                .Collect(new Dictionary<string, string> { ["SV OU Teams"] = ForumUrl }, true);

            Assert.That(Tags(collected["SV OU"]), Is.EqualTo(new[] { "OU1" }));
            Assert.That(Tags(collected["SV UU"]), Is.EqualTo(new[] { "UU1" }));
        }

        [Test]
        public async Task LegacyEntry_ThatIsStillCurrent_IsTakenOverWithoutRequests()
        {
            StoreLegacy(_c, numberOfPages: 1, lastPost: SmogonHtml.DisplayTime(_c.LatestPost), ("legacyC", 1));

            var teams = await Crawl();

            Assert.That(_http.Requests, Has.None.StartsWith(_c.Url));
            Assert.That(Tags(teams), Does.Contain("legacyC").And.Not.Contain("C1"));

            await Crawl();
            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl }));
        }

        [Test]
        public async Task LegacyEntry_ThatIsOutdated_IsReadFromItsLastKnownPage()
        {
            _b.AddPage(new FakePost(23, Old.AddDays(10), "B3"));
            StoreLegacy(_b, numberOfPages: 2, lastPost: SmogonHtml.DisplayTime(Old.AddHours(4)), ("legacyB1", 1), ("legacyB2", 2));

            var teams = await Crawl();

            Assert.That(_http.Requests.Where(url => url.StartsWith(_b.Url)), Is.EqualTo(new[] { _b.Url + "page-2", _b.Url + "page-3" }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B2", "B3", "C1", "legacyB1" }));
        }

        [Test]
        public async Task TeamTypedIntoAPost_IsATeam()
        {
            _d.Pages[0][0] = _d.Pages[0][0] with { Text = PostTextTeamsTests.TypedTeam };

            var teams = await Crawl(afterPublish: () => PostTextTeamsTests.ServeShowdownData(_http));

            var typed = teams.Single(t => t.URL == _d.Url + "page-1#post-41");
            Assert.That(typed.TeamString, Is.EqualTo(PostTextTeamsTests.TypedTeamExport.ReplaceLineEndings("\n")));
            Assert.That(typed.PostDate, Is.EqualTo(SmogonHtml.DisplayTime(Old.AddHours(2))));
            Assert.That(Tags(teams.Where(t => t != typed)), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        /// <summary>
        /// Stores the pages of threads C and D as the parser before typed teams did: D's without teams, C's with its team;
        /// D's newest post from <paramref name="year"/>.
        /// </summary>
        private void StoreAsTheFirstParser(int year)
        {
            var store = new CrawlStateStore(_cache);
            foreach (var thread in new[] { _c, _d })
            {
                var state = store.GetThread(thread.Id)!;
                state.Pages[1].ParserVersion = 0;
                if (thread == _d)
                {
                    state.Pages[1].NewestPostDate = new DateTime(year, 5, 1);
                }
                store.SetThread(thread.Id, state);
            }
        }

        [Test]
        public async Task PageWithoutTeams_ReadByTheFirstParser_UpTo2016_IsReadAgainOnce()
        {
            await Crawl();
            StoreAsTheFirstParser(2016);
            _d.Pages[0][0] = _d.Pages[0][0] with { Text = PostTextTeamsTests.TypedTeam };

            var teams = await Crawl(afterPublish: () => PostTextTeamsTests.ServeShowdownData(_http));

            Assert.That(_http.Requests.Where(url => url.StartsWith("https://www.smogon.com/")), Is.EqualTo(new[] { ForumUrl, _d.Url }));
            Assert.That(teams.Select(t => t.URL), Does.Contain(_d.Url + "page-1#post-41"));
            Assert.That(teams, Has.Count.EqualTo(5));

            teams = await Crawl(afterPublish: () => PostTextTeamsTests.ServeShowdownData(_http));

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl }));
            Assert.That(teams, Has.Count.EqualTo(5));
        }

        [Test]
        public async Task PageWithoutTeams_ReadByTheFirstParser_Since2017_IsNotReadAgain()
        {
            // Outside team forums, posts since 2017 paste their teams.
            await Crawl();
            StoreAsTheFirstParser(2017);

            var teams = await Crawl(afterPublish: () => PostTextTeamsTests.ServeShowdownData(_http));

            Assert.That(_http.Requests, Is.EqualTo(new[] { ForumUrl }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        [Test]
        public async Task TeamsOfTheParserBefore_AreReadAgain_ForListsOfSets()
        {
            await Crawl();
            // As parser 1 stored thread D: with a list of sets taken for a team
            var store = new CrawlStateStore(_cache);
            var state = store.GetThread(_d.Id)!;
            state.Pages[1].ParserVersion = 1;
            state.Pages[1].Teams.Add(new Team(SmogonHtml.TeamText("D1", ""), 0, Old, _d.Url + "#post-41", "Someone", ""));
            store.SetThread(_d.Id, state);

            var teams = await Crawl(afterPublish: () => PostTextTeamsTests.ServeShowdownData(_http));

            Assert.That(_http.Requests.Where(url => url.StartsWith("https://www.smogon.com/")), Is.EqualTo(new[] { ForumUrl, _d.Url }));
            Assert.That(Tags(teams), Is.EqualTo(new[] { "A1", "B1", "B2", "C1" }));
        }

        /// <summary>The first lines of a stored team, as parsers before version 4 left them, and what becomes of them.</summary>
        [TestCase("<span class='smilie smilie--sprite' style='width:40px'>:mon:</span> {0}", false, TestName = "A sprite before the team")]
        [TestCase("<b><a href=\"https://pokepast.es/1\" class=\"link\">{0}</a></b>", false, TestName = "Bold text and a link")]
        [TestCase("\ndata-src=\"a.png\"\ndata-single-image=\"1\"\n>\ndata-url=\"a.png\"\nwidth=\"4\" height=\"3\" loading=\"lazy\" />\n{0}", false, TestName = "The rest of an image")]
        [TestCase("<b>Title</b>\n\n", true, TestName = "A Pokémon without its name")]
        [TestCase("<b>Title</b>\nThis is the text of the post before the spoiler, which is longer than a line of a team.\n{0}", true, TestName = "The text of the post")]
        public async Task HtmlInAStoredTeam_IsTakenOut_AndItsPageOnlyReadAgainIfTheTeamIsNotWhole(string stored, bool isReadAgain)
        {
            await Crawl();
            const string Name = "MonD1x1 @ Leftovers";
            var text = SmogonHtml.TeamText("D1", "");
            var store = new CrawlStateStore(_cache);
            var state = store.GetThread(_d.Id)!;
            state.Pages[1].ParserVersion = 0;
            state.Pages[1].Teams.Add(new Team(stored.Replace("{0}", Name) + text[Name.Length..], 0, Old, _d.Url + "page-1#post-41", "Someone", ""));
            store.SetThread(_d.Id, state);
            _d.Pages[0][0] = _d.Pages[0][0] with { TeamTag = "D1" };

            for (var run = 1; run <= 2; run++)
            {
                var teams = await Crawl();

                Assert.That(_http.Requests, Is.EqualTo(isReadAgain && run == 1 ? new[] { ForumUrl, _d.Url } : [ForumUrl]), "run " + run);
                Assert.That(teams.Single(team => team.URL.StartsWith(_d.Url)).TeamString.Trim(), Is.EqualTo(text.Trim()));
            }
        }

        [TestCase(0, false, 2016, ForumUrl, ExpectedResult = true, TestName = "Version 0, no teams, 2016")]
        [TestCase(0, false, 2017, ForumUrl, ExpectedResult = false, TestName = "Version 0, no teams, 2017")]
        [TestCase(0, false, 2024, "https://www.smogon.com/forums/forums/sv-ou-teams.748/", ExpectedResult = true, TestName = "Version 0, no teams, a tier's teams")]
        [TestCase(0, false, 2019, "https://www.smogon.com/forums/forums/bw-rate-my-team.1061/", ExpectedResult = true, TestName = "Version 0, no teams, Rate My Team")]
        [TestCase(0, false, 2021, "https://www.smogon.com/forums/forums/rmt-archive.84/", ExpectedResult = true, TestName = "Version 0, no teams, RMT archive")]
        [TestCase(0, false, 2022, "https://www.smogon.com/forums/forums/team-showcase.314/", ExpectedResult = true, TestName = "Version 0, no teams, team showcase")]
        [TestCase(0, true, 2012, ForumUrl, ExpectedResult = false, TestName = "Version 0, pasted teams")]
        [TestCase(1, true, 2024, ForumUrl, ExpectedResult = true, TestName = "Version 1, teams")]
        [TestCase(1, false, 2012, ForumUrl, ExpectedResult = false, TestName = "Version 1, no teams")]
        [TestCase(2, true, 2012, ForumUrl, ExpectedResult = false, TestName = "Version 2, teams, read before the minified pages")]
        [TestCase(2, true, 2012, ForumUrl, "2026-12-14T09:36:00Z", ExpectedResult = true, TestName = "Version 2, teams, minified")]
        [TestCase(2, false, 2012, ForumUrl, "2026-12-14T09:36:00Z", ExpectedResult = false, TestName = "Version 2, no teams, minified")]
        [TestCase(3, true, 2012, ForumUrl, "2026-12-14T09:36:00Z", ExpectedResult = false, TestName = "Version 3")]
        public bool PagesOfAnOlderParser_AreReadAgain_WhereThisOneFindsOtherTeams(int version, bool teams, int year, string forumUrl, string fetchedAt = "2026-12-12T02:05:00Z")
        {
            var page = new PageCrawlState
            {
                ParserVersion = version,
                NewestPostDate = new DateTime(year, 12, 31),
                FetchedAt = DateTime.Parse(fetchedAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
            };
            if (teams)
            {
                page.Teams.Add(new Team(SmogonHtml.TeamText("X1", ""), 0, Old, ForumUrl, "Someone", ""));
            }
            return TeamCollector.IsReadAgain(page, forumUrl);
        }

        private void StoreLegacy(FakeThread thread, int numberOfPages, DateTime lastPost, params (string Tag, int Page)[] teams)
        {
            var legacy = new ThreadAnalyzeResult
            {
                CollectedTeams = teams
                    .Select(t => new Team(SmogonHtml.TeamText(t.Tag, ""), 0, Old, thread.Url + "page-" + t.Page + "#post-1", "Old", ""))
                    .ToList(),
                NumberOfPages = numberOfPages,
                LastPost = lastPost,
            };
            _cache.SetString(thread.Url, JsonConvert.SerializeObject(legacy));
        }
    }
}
