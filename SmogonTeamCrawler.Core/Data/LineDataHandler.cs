using System.Text;

namespace SmogonTeamCrawler.Core.Data
{
    /// <summary>The block (spoiler, quote) a line of a post's text is in.</summary>
    public class LineDataHandler
    {
        public bool BlockStarted { get; set; }
        public StringBuilder? BlockTextBuilder { get; set; }
        public string LastLine { get; set; } = "";
    }
}
