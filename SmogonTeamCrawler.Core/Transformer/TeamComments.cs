using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SmogonTeamCrawler.Core.Transformer
{
    /// <summary>Comments that authors write between the Pokémon of a team.</summary>
    internal static partial class TeamComments
    {
        // "EVs: 252 HP / 252 Atk / 252 Def / 252 SpA / 252 SpD / 252 Spe", the longest line of most teams
        private const int MaxLineLength = 61;
        private const int SetsPerTeam = 6;
        private const int MaxMoves = 4;

        /// <summary>Whether a line is too long for a set. Pastes end their lines with spaces, which do not count.</summary>
        public static bool IsTooLong(string line) => line.TrimEnd().Length > MaxLineLength;

        /// <summary>
        /// The sets of a team without the text around them. Null if that leaves no team: lists of sets to choose from,
        /// lists of moves and other posts have long lines too. One species twice is still a team.
        /// </summary>
        public static string[]? Remove(IReadOnlyList<string> lines)
        {
            var sets = new List<List<string>>();
            List<string>? set = null;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var next = i + 1 < lines.Count ? lines[i + 1] : "";
                if (string.IsNullOrWhiteSpace(line))
                {
                    set = set != null && HasMoves(set) ? null : set;
                }
                else if (DetailRegex().IsMatch(line))
                {
                    if (IsTooLong(line))
                    {
                        line = RemarkRegex().Replace(line, "");
                        if (IsTooLong(line))
                        {
                            return null;
                        }
                    }
                    set?.Add(line);
                }
                else if (MoveRegex().IsMatch(line) && !IsTooLong(line))
                {
                    if (set?.Count(MoveRegex().IsMatch) < MaxMoves)
                    {
                        set.Add(line);
                    }
                }
                else if (DetailRegex().IsMatch(next) || (MoveRegex().IsMatch(next) && (set == null || line.Contains('@'))))
                {
                    // Without an item, "BST: 80/116/75/65/75/119" and "[4:19 PM]" are no names.
                    if (line.Contains('@') || (!IsTooLong(line) && line.IndexOfAny([':', ']']) < 0 && (set == null || HasMoves(set))))
                    {
                        sets.Add(set = [line]);
                    }
                    else if (set != null && HasMoves(set))
                    {
                        // A text above a set without name
                        set = null;
                    }
                }
            }
            sets.RemoveAll(one => !HasMoves(one));
            return sets.Count == SetsPerTeam && sets.Select(one => Species(one[0])).Distinct().Count() >= SetsPerTeam - 1
                ? sets.SelectMany(one => one.Append("")).ToArray()
                : null;
        }

        private static bool HasMoves(List<string> set) => set.Exists(line => MoveRegex().IsMatch(line));

        /// <summary>"Garchomp" of "Garchomp (M) @ Choice Scarf" and "Nickname (Garchomp) @ Choice Scarf".</summary>
        private static string Species(string name)
        {
            name = GenderRegex().Replace(name.Split('@')[0], "").Trim();
            var nickname = NicknameRegex().Match(name);
            return (nickname.Success ? nickname.Groups[1].Value : name).Trim().ToLowerInvariant();
        }

        // "Trait" in the export of Pokémon Online, "Timid / Modest Nature"
        [GeneratedRegex(@"^\s*(?:(?:Ability|Trait|Item|EVs|IVs|Nature|Level|Shiny|Happiness|Tera Type|Hidden Power|Gigantamax|Dynamax Level|Pokeball)\s*:|[A-Z][a-z]+(?:\s*/\s*[A-Z][a-z]+)* Nature\b)")]
        private static partial Regex DetailRegex();

        [GeneratedRegex(@"^\s*-\s*[A-Za-z\[]")]
        private static partial Regex MoveRegex();

        // "EVs: 252 HP / 4 Def / 252 SpD (always survives …)"
        [GeneratedRegex(@"\s+[(\[].*$")]
        private static partial Regex RemarkRegex();

        [GeneratedRegex(@"\((?:M|F|N)\)")]
        private static partial Regex GenderRegex();

        [GeneratedRegex(@"\(([^()]+)\)$")]
        private static partial Regex NicknameRegex();
    }
}
