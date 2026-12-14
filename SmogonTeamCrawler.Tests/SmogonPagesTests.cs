#nullable enable
using NUnit.Framework;
using SmogonTeamCrawler.Core.Util;
using SmogonTeamCrawler.Tests.Fakes;
using System.Linq;
using System.Text.RegularExpressions;

namespace SmogonTeamCrawler.Tests
{
    [TestFixture]
    public class SmogonPagesTests
    {
        [TestCase("<html id=\"XF\" data-app=\"public\" data-template=\"forum_view\">", true)] // until 2026-11-23
        [TestCase("<html id=\"forum\" lang=\"en-US\"\n\tdata-app=\"public\"\n\tclass=\"template-forum_view\">", true)] // since 2026-11-24
        [TestCase("<html class=\"has-js template-forum_view is-wide\">", true)]
        [TestCase("<html class=\"template-forum_view_x\">", false)]
        [TestCase("<html class=\"template-forum_list\">", false)]
        [TestCase("<html lang=\"en-US\"><body class=\"template-forum_view\">", false)]
        [TestCase("<html lang=\"en-US\">", false)]
        public void HasTemplate(string html, bool expected)
        {
            Assert.That(SmogonPages.HasTemplate(html, "forum_view"), Is.EqualTo(expected));
        }

        [TestCase("<html id=\"XF\" data-template=\"forum_view\"\n\tdata-container-key=\"node-726\">")] // until 2026-11-23
        [TestCase("<option value=\"{&quot;search_type&quot;:&quot;post&quot;,&quot;c&quot;:{&quot;nodes&quot;:[726],&quot;child_nodes&quot;:1}}\">This forum</option>")] // since 2026-11-24
        public void GetNodeId(string html)
        {
            Assert.That(SmogonPages.GetNodeId(html), Is.EqualTo(726));
        }

        [TestCase("2026-11-26")]
        [TestCase("2026-12-14")]
        public void GetThreadPlace(string loaded)
        {
            var html = loaded == "2026-11-26" ? SavedPages.ThreadPage : SavedPages.ThreadPage2026_12_14;

            Assert.That(SmogonPages.GetThreadPlace(html), Is.EqualTo((3732930L, "Projects", "https://www.smogon.com/forums/forums/national-dex-ubers.857/")));
            Assert.That(SmogonPages.GetThreadPlace(html.Replace("p-breadcrumbs", "breadcrumbs")), Is.Null);
        }

        [TestCase("<h4 class=\"message-name\">")]
        [TestCase("Tester")] // the name in it
        [TestCase("id=\"js-post-")]
        [TestCase(" timestamp=\"")]
        [TestCase("<div class=\"bbWrapper\">")]
        [TestCase("</article>")]
        public void ReadPosts_WantsWhatTheParserReadsFromEveryPost(string marker)
        {
            const string url = "https://www.smogon.com/forums/threads/test.1/";
            var html = SmogonHtml.ThreadPage(new FakeForum("https://www.smogon.com/forums/forums/test.1/").AddThread(1)
                .AddPage(new FakePost(11, new System.DateTime(2026, 11, 24, 12, 0, 0)), new FakePost(12, new System.DateTime(2026, 11, 24, 13, 0, 0))), 1);
            SmogonPages.ReadPosts(html, url);

            html = html.Remove(html.LastIndexOf(marker), marker.Length);

            Assert.That(() => SmogonPages.ReadPosts(html, url), Throws.TypeOf<UnexpectedPageException>().With.Message.Contains("post 2 of 2"));
        }

        [Test]
        public void ReadPosts_TakesTheAuthorFromDataAuthor_AsUntil2026_11_25()
        {
            const string url = "https://www.smogon.com/forums/threads/test.1/";
            var html = SmogonHtml.ThreadPage(new FakeForum("https://www.smogon.com/forums/forums/test.1/").AddThread(1)
                .AddPage(new FakePost(11, new System.DateTime(2026, 11, 24, 12, 0, 0))), 1);
            html = Regex.Replace(html, "\t\t\t<h4 class=\"message-name\">.*</h4>\n", "");
            Assert.That(html, Does.Not.Contain("message-name"));

            var posts = SmogonPages.ReadPosts(html.Replace(SmogonHtml.PostTag + "\n", SmogonHtml.PostTag + "\n\t\tdata-author=\"Tester\"\n"), url);

            Assert.That(posts.Single().Author, Is.EqualTo("Tester"));
        }

        [Test]
        public void ReadPosts_PassesThePageOf2026_11_26_ButNotWithoutTheAuthorLineOfAPost()
        {
            var url = SavedPages.ThreadPageUrl + "page-29";
            SmogonPages.ReadPosts(SavedPages.ThreadPage, url);

            // The line end stays: git checks the fixture out with \r\n on Windows.
            var author = Regex.Matches(SavedPages.ThreadPage, "<h4 class=\"message-name\">.*?</h4>")[1];
            var html = SavedPages.ThreadPage.Remove(author.Index, author.Length);

            Assert.That(() => SmogonPages.ReadPosts(html, url),
                Throws.TypeOf<UnexpectedPageException>().With.Message.Contains("post 2 of 21 has no author"));
        }

        [TestCase(1793904534, "2026-11-05 13:48")] // "Nov 5, 2026 at 1:48 PM" until 2026-12-12
        [TestCase(1777217381, "2026-04-26 11:29")] // summer time
        [TestCase(1796632446, "2026-12-07 03:34")] // "Monday at 3:34 AM", title "Dec 7, 2026 (6 days, 4 hours, 11 minutes ago)"
        public void ToDisplayTime(long timestamp, string expected)
        {
            Assert.That(SmogonPages.ToDisplayTime(timestamp).ToString("yyyy-MM-dd HH:mm"), Is.EqualTo(expected));
        }

        private const string Reactions = "<span class=\"u-srOnly\">Reactions:</span>";
        private const string ReactionsLink = "<overlay-click cache=\"false\"><a class=\"reactionsBar-link\" href=\"/forums/posts/1/reactions\" rel=\"nofollow\">";

        [TestCase("<div class=\"reactionsBar js-reactionsList \">\n</div>", 0)]
        [TestCase(Reactions + "\r\n" + ReactionsLink + "<bdi>A</bdi></a></overlay-click>", 1)] // the names on the next line until 2026-12-12
        [TestCase(Reactions + ReactionsLink + "<bdi>A</bdi> and <bdi>B</bdi></a></overlay-click>", 2)]
        [TestCase(Reactions + ReactionsLink + "<bdi>A</bdi>, <bdi>B</bdi>, <bdi>C</bdi> and 1 other person</a></overlay-click>", 4)]
        [TestCase(Reactions + ReactionsLink + "<bdi>A</bdi>, <bdi>B</bdi>, <bdi>C</bdi> and 1,188 others</a></overlay-click>", 1191)]
        [TestCase(Reactions + ReactionsLink + "<b>A</b></a></overlay-click>", null)]
        [TestCase(ReactionsLink + "<bdi>A</bdi></a></overlay-click>", null)]
        public void GetLikes(string post, int? expected)
        {
            Assert.That(SmogonPages.GetLikes(post), Is.EqualTo(expected));
        }

        [TestCase("2026-11-26")]
        [TestCase("2026-12-14")]
        public void GetLikes_IsTheNumberSmogonCounts(string loaded)
        {
            var posts = (loaded == "2026-11-26" ? SavedPages.ThreadPage : SavedPages.ThreadPage2026_12_14).Split("<article class=\"message js-post")[1..];

            Assert.That(posts.Select(SmogonPages.GetLikes),
                Is.EqualTo(posts.Select(post => (int?)int.Parse(Regex.Match(post, "itemprop=\"userInteractionCount\" content=\"(\\d+)\"").Groups[1].Value))));
            Assert.That(posts.Sum(SmogonPages.GetLikes), Is.EqualTo(loaded == "2026-11-26" ? 41 : 50));
        }

        [TestCase("author", "<h4 class=\"message-name\">.*?</h4>")]
        [TestCase("date", "<dynamic-time timestamp=\"\\d+\"")]
        [TestCase("readable likes", "</bdi>")]
        public void ReadPosts_PassesThePageOf2026_12_14_ButNotAPostThatCannotBeReadInFull(string missing, string marker)
        {
            var url = SavedPages.ThreadPageUrl + "page-29";
            SmogonPages.ReadPosts(SavedPages.ThreadPage2026_12_14, url);

            var post2 = SavedPages.ThreadPage2026_12_14.IndexOf("id=\"js-post-11186256\"");
            var html = new Regex(marker).Replace(SavedPages.ThreadPage2026_12_14, "", 1, post2);

            Assert.That(() => SmogonPages.ReadPosts(html, url),
                Throws.TypeOf<UnexpectedPageException>().With.Message.Contains("post 2 of 24 has no " + missing));
        }

        [Test]
        public void IsBotCheck_KnowsTheGateCookieOf2026_11_24_ButNotAPostAboutIt()
        {
            Assert.That(SmogonPages.IsBotCheck(SmogonHtml.BotCheck.Replace("xf_smogon_gate", "forum_gate").Replace("Checking your browser...", "")), Is.True);
            Assert.That(SmogonPages.IsBotCheck("<html class=\"template-thread_view\"><p>Checking your browser... \"forum_gate=\"</p></html>"), Is.False);
        }
    }
}
