using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace SmogonTeamCrawler.Core.Util
{
    /// <summary>
    /// Smogon answered with a bot check or block page instead of the requested content.
    /// The crawl stops so that the cached state is not overwritten with empty results.
    /// </summary>
    public class SmogonAccessBlockedException : Exception
    {
        public string Url { get; }

        public SmogonAccessBlockedException(string url)
            : base($"Smogon returned a bot check instead of the page {url}. The crawl was stopped and the cache was left untouched.")
        {
            Url = url;
        }
    }

    /// <summary>
    /// A page did not look like the expected forum page (changed markup, error page, ...).
    /// The crawl stops so that the cached state is not overwritten with empty results.
    /// </summary>
    public class UnexpectedPageException : Exception
    {
        public string Url { get; }

        public UnexpectedPageException(string url, string reason)
            : base($"Unexpected content at {url}: {reason}. The crawl was stopped and the cache was left untouched.")
        {
            Url = url;
        }
    }

    /// <summary>A post of a thread page. The text is its HTML from the bbWrapper on.</summary>
    internal sealed record ThreadPost(long Id, string Author, DateTime Date, int Likes, string Text);

    internal static partial class SmogonPages
    {
        /// <summary>Page 1 is requested without suffix, since ".../page-1" answers with a redirect (one extra request).</summary>
        public static string PageUrl(string baseUrl, int page) => page <= 1 ? baseUrl : baseUrl + "page-" + page;

        public static bool IsBotCheck(string html) =>
            html.Contains("xf_smogon_gate") || ((html.Contains("forum_gate=") || html.Contains("Checking your browser")) && !HasTemplate(html));

        /// <summary>
        /// Whether the html tag names the XenForo template (any if null): data-template="forum_list" until 2026-11-23,
        /// the class template-forum_list since 2026-11-24.
        /// </summary>
        public static bool HasTemplate(string html, string? template = null)
        {
            var name = template == null ? "[^\"\\s]+" : Regex.Escape(template);
            return Regex.IsMatch(html, "<html\\b[^>]*?\\s(?:data-template=\"" + name + "\"|class=\"(?:[^\"]*\\s)?template-" + name + "[\"\\s])");
        }

        /// <summary>Forum index, category and forum listing pages carry the XenForo template name on the html tag.</summary>
        public static void EnsureTemplate(string html, string url, string template)
        {
            if (IsBotCheck(html))
            {
                throw new SmogonAccessBlockedException(url);
            }
            if (!HasTemplate(html, template))
            {
                throw new UnexpectedPageException(url, "expected the XenForo template '" + template + "'");
            }
        }

        /// <summary>
        /// The posts of a thread page. They are cut out by their &lt;article&gt; element, not by lines: since 2026-12-14
        /// Smogon minifies its pages, and several posts can share a line. A page with a post that cannot be read in full throws:
        /// stored, it would replace its teams (on 2026-11-26 ten pages lost the authors and dates of 133 teams).
        /// </summary>
        public static IReadOnlyList<ThreadPost> ReadPosts(string html, string url)
        {
            if (IsBotCheck(html))
            {
                throw new SmogonAccessBlockedException(url);
            }
            var starts = PostStartRegex().Matches(html);
            if (starts.Count == 0)
            {
                throw new UnexpectedPageException(url, "the page contains no posts");
            }
            var posts = new List<ThreadPost>();
            for (var i = 0; i < starts.Count; i++)
            {
                var next = i + 1 < starts.Count ? starts[i + 1].Index : html.Length;
                var article = GetArticle(html[starts[i].Index..next]) ?? throw Unreadable("closing </article>");
                var author = GetAuthor(article) is { Length: > 0 } name ? name : throw Unreadable("author (data-author or a name in <h4 class=\"message-name\">)");
                var id = PostIdRegex().Match(article) is { Success: true } postId ? long.Parse(postId.Groups[1].Value) : throw Unreadable("id=\"js-post-N\"");
                var date = GetFirstTimestamp(PostHeaderRegex().Match(article).Value) ?? throw Unreadable("date (the timestamp of the first time tag in its message-attribution--split header)");
                var text = article.IndexOf("<div class=\"bbWrapper\">", StringComparison.Ordinal) is >= 0 and var start ? article[start..] : throw Unreadable("text (bbWrapper)");
                var likes = GetLikes(article) ?? throw Unreadable("readable likes (the names after \"Reactions:\")");
                posts.Add(new ThreadPost(id, author, ToDisplayTime(date), likes, text));

                UnexpectedPageException Unreadable(string missing) => new(url, $"post {i + 1} of {starts.Count} has no {missing}");
            }
            return posts;
        }

        [GeneratedRegex("<(/?)article\\b")]
        private static partial Regex ArticleTagRegex();

        /// <summary>The article element <paramref name="html"/> starts with, without its closing tag; null if it is not closed.</summary>
        private static string? GetArticle(string html)
        {
            var depth = 0;
            foreach (Match tag in ArticleTagRegex().Matches(html))
            {
                depth += tag.Groups[1].Length == 0 ? 1 : -1;
                if (depth == 0)
                {
                    return html[..tag.Index];
                }
            }
            return null;
        }

        // Until 2026-11-23 also data-content="post-N"
        [GeneratedRegex("\\sid=\"js-post-(\\d+)\"")]
        private static partial Regex PostIdRegex();

        [GeneratedRegex("<header class=\"message-attribution message-attribution--split\">.*?</header>", RegexOptions.Singleline)]
        private static partial Regex PostHeaderRegex();

        [GeneratedRegex("\\sdata-author=\"([^\"]+)\"")]
        private static partial Regex DataAuthorRegex();

        /// <summary>A post's author: data-author="Name" until 2026-11-25, since then the message-name heading.</summary>
        private static string? GetAuthor(string post) =>
            DataAuthorRegex().Match(post) is { Success: true } author ? author.Groups[1].Value : GetMessageName(post);

        [GeneratedRegex("<h4 class=\"message-name\">(.*?)</h4>", RegexOptions.Singleline)]
        private static partial Regex MessageNameRegex();

        [GeneratedRegex("<[^>]*>")]
        private static partial Regex TagRegex();

        /// <summary>
        /// The name in the first message-name heading of <paramref name="text"/>, without tags; null if it has none. Since
        /// 2026-11-26 the only place of a post's author: &lt;h4 class="message-name"&gt;…&lt;span itemprop="name"&gt;Name&lt;/span&gt;…&lt;/h4&gt;.
        /// </summary>
        public static string? GetMessageName(string text)
        {
            var name = MessageNameRegex().Match(text);
            return name.Success ? TagRegex().Replace(name.Groups[1].Value, string.Empty).Trim() : null;
        }

        // The names follow in a link: on the same line since 2026-12-13, before that on the next one.
        [GeneratedRegex("<span class=\"u-srOnly\">Reactions:</span>(.*?</a>)", RegexOptions.Singleline)]
        private static partial Regex ReactionsRegex();

        [GeneratedRegex("</bdi> and ([\\d,]+) other(?:s| person)</a>")]
        private static partial Regex OtherReactionsRegex();

        /// <summary>
        /// The number of reactions to a post: the names in its reactions bar, and the others it only counts ("and 2 others").
        /// 0 for a post without reactions, null if it has some that cannot be read.
        /// </summary>
        public static int? GetLikes(string post)
        {
            var reactions = ReactionsRegex().Match(post);
            if (!reactions.Success)
            {
                return post.Contains("reactionsBar-link", StringComparison.Ordinal) ? null : 0;
            }
            var names = reactions.Groups[1].Value;
            var likes = names.Split("</bdi>").Length - 1;
            if (OtherReactionsRegex().Match(names) is { Success: true } others)
            {
                likes += int.Parse(others.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
            }
            return likes > 0 ? likes : null;
        }

        // Smogon shows guests US Eastern time.
        private static readonly TimeZoneInfo DisplayTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        /// <summary>
        /// A Unix time as Smogon displays it, to the minute, which is how post dates are stored. Until 2026-12-12 they were read
        /// from the time tag's title ("Nov 5, 2026 at 3:35 PM"). Since 2026-12-13 the title has only the half that the text does
        /// not show: "3:35 PM (37 days, ... ago)" next to "Nov 5, 2026", and for a week "Dec 7, 2026 (6 days, ... ago)" next to
        /// "Monday at 3:34 AM".
        /// </summary>
        public static DateTime ToDisplayTime(long timestamp) =>
            TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(timestamp - timestamp % 60), DisplayTimeZone).DateTime;

        // "message js-post …" since Smogon's markup change of November 2026, before that "message message--post js-post …"
        // (or message--article for the first post of article threads)
        [GeneratedRegex("<article class=\"message [^\"]*\\bjs-post\\b")]
        private static partial Regex PostStartRegex();

        [GeneratedRegex("class=\"pageNav-page[^\"]*\"[^>]*>\\s*<a[^>]*>\\s*(\\d+)\\s*</a>")]
        private static partial Regex PageNavPageRegex();

        [GeneratedRegex("class=\"pageNav-page pageNav-page--current[^\"]*\"[^>]*>\\s*<a[^>]*>\\s*(\\d+)\\s*</a>")]
        private static partial Regex CurrentPageRegex();

        /// <summary>The page shown, from the page navigation (a post link like ".../post-123" lands on the page of the post).</summary>
        public static int GetCurrentPage(string html)
        {
            var current = CurrentPageRegex().Match(html);
            return current.Success && int.TryParse(current.Groups[1].Value, out var page) ? page : 1;
        }

        [GeneratedRegex("\\btimestamp=\"(\\d+)\"")]
        private static partial Regex TimestampRegex();

        /// <summary>
        /// The Unix time of a &lt;time&gt; tag, given with the tag that follows it: data-timestamp="N" on the tag until
        /// 2026-11-25, since 2026-11-26 timestamp="N" on the &lt;dynamic-time&gt; inside it. Null if it has none.
        /// </summary>
        public static long? GetTimestamp(string timeTag)
        {
            var timestamp = TimestampRegex().Match(timeTag);
            return timestamp.Success ? long.Parse(timestamp.Groups[1].Value) : null;
        }

        // With the <dynamic-time> inside it, which holds the timestamp since 2026-11-26
        [GeneratedRegex("<time\\s[^>]*>(?:\\s*<dynamic-time\\s[^>]*>)?")]
        private static partial Regex TimeTagRegex();

        /// <summary>The Unix time of the first time tag in <paramref name="text"/>; null if there is no tag, or it has none.</summary>
        public static long? GetFirstTimestamp(string text) => GetTimestamp(TimeTagRegex().Match(text).Value);

        [GeneratedRegex("\\.(\\d+)/?$")]
        private static partial Regex NodeIdRegex();

        /// <summary>The node ID of a forum URL (".../forums/overused.726/" is 726), null if there is none (".../forums/gen1/").</summary>
        public static long? GetForumId(string forumUrl)
        {
            var id = NodeIdRegex().Match(forumUrl);
            return id.Success ? long.Parse(id.Groups[1].Value) : null;
        }

        [GeneratedRegex("<link rel=\"canonical\" href=\"[^\"]*/forums/threads/(?:[^\"/]*\\.)?(\\d+)/")]
        private static partial Regex CanonicalThreadRegex();

        [GeneratedRegex("<ul class=\"p-breadcrumbs\\b.*?</ul>", RegexOptions.Singleline)]
        private static partial Regex BreadcrumbsRegex();

        [GeneratedRegex("<a href=\"(/forums/forums/[^\"]+)\"")]
        private static partial Regex ForumLinkRegex();

        [GeneratedRegex("<h1 class=\"p-title-value\"><span class=\"label\\b[^>]*>(.*?)</span>", RegexOptions.Singleline)]
        private static partial Regex ThreadPrefixRegex();

        /// <summary>
        /// The thread that a thread page shows, which is another one for a merged thread, with its prefix and its forum, the last
        /// one of the breadcrumbs. Null if the page does not name thread or forum.
        /// </summary>
        public static (long ThreadId, string Prefix, string ForumUrl)? GetThreadPlace(string html)
        {
            var thread = CanonicalThreadRegex().Match(html);
            var forum = ForumLinkRegex().Matches(BreadcrumbsRegex().Match(html).Value).LastOrDefault();
            return thread.Success && forum != null
                ? (long.Parse(thread.Groups[1].Value), WebUtility.HtmlDecode(ThreadPrefixRegex().Match(html).Groups[1].Value).Trim(), Common.SMOGON_URL + forum.Groups[1].Value)
                : null;
        }

        [GeneratedRegex("data-container-key=\"node-(\\d+)\"")]
        private static partial Regex ContainerKeyRegex();

        // Since 2026-11-24 only the quick search's "This forum" option names the node: {"search_type":"post","c":{"nodes":[525],...}}
        [GeneratedRegex("&quot;c&quot;:\\{&quot;nodes&quot;:\\[(\\d+)\\]")]
        private static partial Regex SearchNodeRegex();

        /// <summary>The node ID of the forum a listing page belongs to, from its html tag or quick search; null if it has none.</summary>
        public static long? GetNodeId(string listingHtml)
        {
            var id = ContainerKeyRegex().Match(listingHtml);
            id = id.Success ? id : SearchNodeRegex().Match(listingHtml);
            return id.Success ? long.Parse(id.Groups[1].Value) : null;
        }

        public static int GetNumberOfPages(string html)
        {
            var pages = 1;
            if (!html.Contains("<nav class=\"pageNavWrapper"))
            {
                return pages;
            }
            foreach (Match match in PageNavPageRegex().Matches(html))
            {
                if (int.TryParse(match.Groups[1].Value, out var page) && page > pages)
                {
                    pages = page;
                }
            }
            return pages;
        }
    }
}
