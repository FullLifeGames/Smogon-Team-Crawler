#nullable enable
using NUnit.Framework;
using SmogonTeamCrawler.Core.Collector;
using SmogonTeamCrawler.Core.Util;
using SmogonTeamCrawler.Tests.Fakes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SmogonTeamCrawler.Tests
{
    [TestFixture]
    public class ThreadPageTests
    {
        [Test]
        public async Task Page_Of2026_11_26_GivesTheAuthorsAndDatesOf2026_11_25()
        {
            var page = await Collector().AnalyzePageAsync(SavedPages.ThreadPageUrl, 29, SavedPages.ThreadPage, "", DateTime.UtcNow);

            // The 19 teams of the run of 2026-11-25 (author and likes as in its log, the old markup), one posted since, and the
            // second link of a line
            var teams = page.Teams.Select(team => (Post: team.URL[(team.URL.IndexOf('#') + 1)..], team.PostedBy, team.Likes, team.PostDate)).ToList();
            Assert.That(teams.Distinct(), Is.EqualTo(new[]
            {
                ("post-11186177", "Sami", 5, new DateTime(2026, 11, 5, 13, 48, 0)),
                ("post-11190622", "Sami", 4, new DateTime(2026, 11, 10, 11, 40, 0)),
                ("post-11190675", "Ebony God", 5, new DateTime(2026, 11, 10, 12, 50, 0)),
                ("post-11190702", "TheShowdownHero", 3, new DateTime(2026, 11, 10, 13, 24, 0)),
                ("post-11192126", "Cancel cult", 2, new DateTime(2026, 11, 12, 15, 44, 0)),
                ("post-11192645", "Sami", 3, new DateTime(2026, 11, 13, 12, 20, 0)),
                ("post-11197006", "Sami", 2, new DateTime(2026, 11, 18, 7, 42, 0)),
                ("post-11200680", "Sami", 0, new DateTime(2026, 11, 23, 6, 52, 0)),
                ("post-11200683", "OatIsHere", 1, new DateTime(2026, 11, 23, 6, 57, 0)),
                ("post-11200684", "Sami", 1, new DateTime(2026, 11, 23, 7, 8, 0)),
                ("post-11201742", "TheShowdownHero", 0, new DateTime(2026, 11, 24, 12, 25, 0)),
                ("post-11202459", "Cancel cult", 0, new DateTime(2026, 11, 25, 15, 3, 0)),
            }));
            Assert.That(teams, Has.Count.EqualTo(21));
            Assert.That(teams.Count(team => team.Post == "post-11186177"), Is.EqualTo(6));
            Assert.That(teams.Count(team => team.Post == "post-11197006"), Is.EqualTo(4));
            Assert.That(page.Teams.All(team => team.URL.StartsWith(SavedPages.ThreadPageUrl + "page-29#post-")), Is.True);
            Assert.That(page.NewestPostDate, Is.EqualTo(new DateTime(2026, 11, 25, 15, 3, 0)));
            Assert.That(teams.Count(team => team.Post == "post-11190622"), Is.EqualTo(2), "two links in one line");
        }

        [Test]
        public async Task Page_Of2026_12_14_GivesTheTeamsAsBefore_WithTheLikesOfThatDay()
        {
            var before = await Collector().AnalyzePageAsync(SavedPages.ThreadPageUrl, 29, SavedPages.ThreadPage, "", DateTime.UtcNow);

            var page = await Collector().AnalyzePageAsync(SavedPages.ThreadPageUrl, 29, SavedPages.ThreadPage2026_12_14, "", DateTime.UtcNow);

            Assert.That(page.Teams.Take(21).Select(team => (team.URL, team.PostedBy, team.PostDate, team.TeamString)),
                Is.EqualTo(before.Teams.Select(team => (team.URL, team.PostedBy, team.PostDate, team.TeamString))));
            Assert.That(page.Teams.Single(team => team.URL.EndsWith("#post-11202459")).Likes, Is.EqualTo(1), "0 on 2026-11-26");
            // The four teams of a post written since
            Assert.That(page.Teams.Skip(21).Select(team => (team.URL, team.PostedBy, team.Likes, team.PostDate)),
                Is.EqualTo(Enumerable.Repeat((SavedPages.ThreadPageUrl + "page-29#post-11208203", "Sami", 2, new DateTime(2026, 12, 3, 5, 39, 0)), 4)));
        }

        [Test]
        public async Task LinkedSpritesSideBySide_GiveEachPasteOnce()
        {
            // As in post 11208516: a link per Pokémon, all in one line since 2026-12-14
            static string Sprite(string paste) => $"<a href=\"https://pokepast.es/{paste}\" target=\"_blank\" class=\"link\" rel=\"nofollow ugc noopener\"><img src=\"https://www.smogon.com/__uploads/x.png\"\n\t\t style=\"\" width=\"80\" height=\"80\" /></a>\n";

            var teams = await ReadPost(Sprite("aa") + Sprite("aa") + Sprite("bb") + "<br />\n" + Sprite("cc") + Sprite("aa") + "<br />\n");

            Assert.That(teams.Select(team => team.TrimStart()[..5]), Is.EqualTo(new[] { "Monaa", "Monbb", "Moncc" }));
        }

        [Test]
        public async Task SpoilerThatStartsWithASprite_GivesTheTeamWithoutIt()
        {
            // As in post 11191356
            const string Sprite = "<span class='smilie smilie--sprite' style='background-image:url(\"/__assets/sprites/xy/mon.gif\");width:63px;height:82px'>:sv/mon:</span><br />\n";
            const string Spoiler = "<details><summary title=\"Click to reveal or hide spoiler\">Title</summary><div>";

            var teams = await ReadPost(Spoiler + Spoiler + Sprite + SmogonHtml.TeamText("A", "<br />") + "</div></details>\n"
                + Spoiler + Sprite + SmogonHtml.TeamText("B", "<br />") + "</div></details></div></details>\n");

            Assert.That(teams.Select(team => team.Split('\n')[0]), Is.EqualTo(new[] { "MonAx1 @ Leftovers", "MonBx1 @ Leftovers" }));
        }

        [Test]
        public async Task HtmlInASpoiler_IsNotPartOfTheTeam()
        {
            const string Link = "<a href=\"https://www.youtube.com/watch?v=1\" target=\"_blank\" class=\"link\" rel=\"nofollow ugc noopener\">";
            const string Image = "<lightbox-image class=\"bbImageWrapper \" title=\"a.png\"><img src=\"a.png\" class=\"bbImage\" style=\"\" width=\"\" height=\"\" /></lightbox-image>";
            var plain = SmogonHtml.TeamText("A", "<br />");
            // As in posts 11114236 and 8545194: names in links and bold, a picture above a Pokémon
            var text = plain.Replace("MonAx1 @", Link + Image + "</a><b>MonAx1</b> @").Replace("MonAx2 @", Link + "MonAx2</a> @")
                .Replace("MonAx3 @ Leftovers", Image + "<br />\n<b>MonAx3 @ Leftovers").Replace("MonAx4", "<3 (MonAx4)".Replace("<", "&lt;"));

            var teams = await ReadPost("<details><summary title=\"Click to reveal or hide spoiler\">Title</summary><div>" + text + "</div></details>\n");

            Assert.That(teams.Single().TrimEnd(), Is.EqualTo(plain.Replace("<br />", "").Replace("MonAx4", "&lt;3 (MonAx4)").TrimEnd()));
        }

        private static async Task<List<string>> ReadPost(string text)
        {
            var thread = new FakeThread(1).AddPage(new FakePost(11, new DateTime(2026, 12, 14), Text: text));
            var page = await Collector().AnalyzePageAsync(thread.Url, 1, SmogonHtml.Minified(SmogonHtml.ThreadPage(thread, 1)), "", DateTime.UtcNow);
            return page.Teams.Select(team => team.TeamString).ToList();
        }

        [TestCase("author")]
        [TestCase("date")]
        public async Task Page_Of2026_11_26_WithoutTheAuthorOrDateOfAPost_IsNotRead(string unreadable)
        {
            var page = unreadable == "author"
                ? new Regex("<h4 class=\"message-name\">.*?</h4>").Replace(SavedPages.ThreadPage, "", 1)
                : new Regex(" timestamp=\"1793904534\"").Replace(SavedPages.ThreadPage, "", 1);
            Assert.That(page, Is.Not.EqualTo(SavedPages.ThreadPage));

            var stop = await Assert.ThrowsAsync<UnexpectedPageException>(() => Collector().AnalyzePageAsync(SavedPages.ThreadPageUrl, 29, page, "", DateTime.UtcNow));
            Assert.That(stop!.Message, Does.Contain($"post 1 of 21 has no {unreadable}"));
        }

        /// <summary>Each paste answers with a team tagged with its ID ("Mon97119fb9ac5c7851x1 @ ...").</summary>
        private static TeamCollector Collector()
        {
            var http = new FakeHttpHandler();
            http.Prefix("https://pokepast.es/", url => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SmogonHtml.Pokepaste(url["https://pokepast.es/".Length..])),
            });
            return new TeamCollector(new InMemoryDistributedCache(), new CollectorOptions { HttpClient = new HttpClient(http) });
        }
    }
}
