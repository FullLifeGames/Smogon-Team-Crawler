using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SmogonTeamCrawler.Core.Transformer
{
    /// <summary>
    /// The Showdown format of a team from the name of its forum: "Gen 9 OU Archive" is gen9ou, "SS NU" is gen8nu.
    /// No format is better than a wrong one: a thread about another format, and a team that does not fit the generation
    /// (team dumps of tournaments hold several), get none.
    /// </summary>
    internal static partial class ForumTier
    {
        /// <summary>The formats as forums and threads call them, longer names before those they contain.</summary>
        private static readonly (Regex Names, string Format)[] _formats =
        [
            (Words("doubles ou|dou"), "doublesou"),
            (Words("doubles uu|duu"), "doublesuu"),
            (Words("2v2( doubles)?"), "2v2doubles"),
            (Words("doubles"), "doubles"),
            (Words("ubers uu|uubers"), "ubersuu"),
            (Words("ubers?"), "ubers"),
            (Words("(lc|little cup) ?uu"), "lcuu"),
            (Words("little cup|lc"), "lc"),
            (Words("overused|ou"), "ou"),
            (Words("underused|uu"), "uu"),
            (Words("rarely ?used|ru"), "ru"),
            (Words("never ?used|nu"), "nu"),
            (Words("pu"), "pu"),
            (Words("zeroused|zu"), "zu"),
            (Words("monotype"), "monotype"),
            (Words("anything goes|ag"), "anythinggoes"),
            (Words("nfe"), "nfe"),
            (Words("1v1"), "1v1"),
            (Words("almost any ability|aaa|aaarchive"), "almostanyability"),
        ];

        private static readonly string[] _formatsWithoutUbers = ["ou", "uu", "ru", "nu", "pu", "zu", "doublesou"];

        /// <summary>What else a forum or a thread can be about.</summary>
        private static readonly Regex _otherFormats = Words(
            @"champions(?! league)|[ornpz]?ubl|sub zero used|su|\d+u|(?<!snake )draft|vgc?|bss|battle (spot|stadium)|cap|oms?"
            + "|other (tiers|metas|metagames)|alternative metagames|ams|lower tiers|(side|modded) formats|stabmons|(balanced |pure )?hackmons|bh"
            + "|godly gift|camomons|camuumons|mix and mega|35 pokes|monoletter|ndag|ndbh|solgaleo|free the brokens|goofy ahh|lgpe|lets go|bdsp|frlg|stadium");

        private static readonly (Regex Names, int Generation)[] _generations =
        [
            (Words("gen(eration)? ?9|sv|scarlet( and)? violet"), 9),
            (Words("gen(eration)? ?8|ss|swsh|sword( and)? shield"), 8),
            (Words("gen(eration)? ?7|usu?m|sm|sun( and)? moon"), 7),
            (Words("gen(eration)? ?6|oras|xy"), 6),
            (Words("gen(eration)? ?5|bw2?"), 5),
            (Words("gen(eration)? ?4|dpp?|hgss"), 4),
            (Words("gen(eration)? ?3|adv|rse"), 3),
            (Words("gen(eration)? ?2|gsc"), 2),
            (Words("gen(eration)? ?1|rby"), 1),
        ];

        private static readonly Regex _oldGenerations = Words("old ?gens?|past gen(eration)?s");
        private static readonly Regex _nationalDex = Words("national ?dex|nat ?dex|nd|ndou");

        /// <summary>The words of a forum's name that say nothing about its format.</summary>
        private static readonly Regex _archive = Words("archives?|tiering action");

        /// <summary>National Dex tournaments ("ndpl", "ndwc") play its tiers side by side: their teams can be of any.</summary>
        private static readonly Regex _nationalDexTournaments = Words("(ss|sv)?nd[a-z]+|dump");

        [GeneratedRegex(@"^gen(\d)")]
        private static partial Regex CategoryGeneration();

        [GeneratedRegex(@"/threads/([^/]*?)(\.\d+)?(/|$)")]
        private static partial Regex ThreadName();

        [GeneratedRegex(@"[^\p{L}\p{N}]+")]
        private static partial Regex Separators();

        private static Regex Words(string names) => new($@"(?<= )({names})(?= )", RegexOptions.Compiled);

        /// <param name="forum">The forum's name after the generation of its category: "gen9Gen 8 National Dex".</param>
        /// <param name="url">The URL of the post.</param>
        public static string? Find(string forum, string url, string teamText)
        {
            var category = CategoryGeneration().Match(forum);
            var name = Read(forum[category.Length..]);
            var format = name.Formats.Count == 1 ? name.Formats[0] : name.NationalDex && name.Formats.Count == 0 ? "ou" : null;
            if (!category.Success || format == null || name.HasOtherFormat || name.Rest.Length > 0)
            {
                return null;
            }

            var thread = Read(Uri.UnescapeDataString(ThreadName().Match(url).Groups[1].Value));
            if (thread.HasOtherFormat
                || (thread.NationalDex && !name.NationalDex)
                || thread.Formats.Exists(other => other != format && !(other == "doubles" && format == "doublesou"))
                || (name.NationalDex && format == "ou" && _nationalDexTournaments.IsMatch($" {thread.Rest} ")))
            {
                return null;
            }

            // A thread can name its generation in a forum for old ones ("adv-uu-resources"), but not hold several. The generation
            // of the category is only right for a forum that names none: "gen9SS NatDex Archive" is about generation 8.
            var mixed = name.OldGenerations || thread.OldGenerations;
            if (thread.Generations.Count > 1 || (mixed && thread.Generations.Count == 0))
            {
                return null;
            }
            var generation = thread.Generations.Concat(name.Generations).Append(int.Parse(category.Groups[1].Value)).First();
            if (!TeamContent.FitsGeneration(teamText, generation, name.NationalDex)
                || (_formatsWithoutUbers.Contains(format) && TeamContent.IsOfUbers(teamText)))
            {
                return null;
            }
            return $"gen{generation}" + (name.NationalDex ? "nationaldex" + (format == "ou" ? "" : format) : format);
        }

        private sealed record Naming(List<int> Generations, List<string> Formats, bool NationalDex, bool HasOtherFormat, bool OldGenerations, string Rest);

        private static Naming Read(string text)
        {
            var rest = $" {Separators().Replace(text.ToLowerInvariant(), " ").Trim()} ";
            bool Take(Regex names)
            {
                var length = rest.Length;
                rest = names.Replace(rest, "");
                return rest.Length < length;
            }

            var oldGenerations = Take(_oldGenerations);
            var generations = _generations.Where(generation => Take(generation.Names)).Select(generation => generation.Generation).ToList();
            var nationalDex = Take(_nationalDex);
            var hasOtherFormat = Take(_otherFormats);
            var formats = _formats.Where(format => Take(format.Names)).Select(format => format.Format).ToList();
            Take(_archive);
            return new Naming(generations, formats, nationalDex, hasOtherFormat, oldGenerations, rest.Trim());
        }
    }
}
