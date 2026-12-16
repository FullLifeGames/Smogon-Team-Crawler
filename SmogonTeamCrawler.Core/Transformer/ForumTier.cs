using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SmogonTeamCrawler.Core.Data;

namespace SmogonTeamCrawler.Core.Transformer
{
    /// <summary>
    /// The Showdown format of a team from the name of its forum: "Gen 9 OU Archive" is gen9ou, "SS NU" is gen8nu. In a forum
    /// about several formats, the URL of the thread has to name it: "adv-zeroused" is gen3zu.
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
            (Words("balanced hackmons|bh"), "balancedhackmons"),
            (Words("pure hackmons"), "purehackmons"),
            (Words("stabmons"), "stabmons"),
            (Words("camomons"), "camomons"),
            (Words("godly gift"), "godlygift"),
            (Words("inheritance"), "inheritance"),
            (Words("orre colosseum"), "orrecolosseum"),
            (Words("35 pokes"), "35pokes"),
        ];

        private static readonly string[] _formatsWithoutUbers = ["ou", "uu", "ru", "nu", "pu", "zu", "doublesou"];

        /// <summary>What else a forum or a thread can be about.</summary>
        private static readonly Regex _otherFormats = Words(
            @"champions(?! league)|[ournpz]?u?bl|sub zero used|su|\d+u|(?<!snake )draft|trios|vgc?|bss|battle (spot|stadium)|stadium|cap|oms?|ams"
            + "|(other|alternative|alt) metagames|((other|lower) )?tiers|(other )?metas|side formats|modded|camuumons|mix and mega|tradebacks"
            + "|200|dp p|monoletter|ndag|ndbh|solgaleo|free the brokens|goofy ahh|frlg"
            + "|pok[eé]bilities|tier shift aaa|mix n boosted|vg|expansion pa[ck]+|poa dex");

        private static readonly (Regex Names, string Generation)[] _generations =
        [
            (Words("bdsp"), "gen8bdsp"),
            (Words("let ?s go pikachu eevee|lgpe"), "gen7letsgo"),
            (Words("gen(eration)? ?9|sv|scarlet( and)? violet"), "gen9"),
            (Words("gen(eration)? ?8|ss|swsh|sword( and)? shield"), "gen8"),
            (Words("gen(eration)? ?7|usu?m|sm|sun( and)? moon"), "gen7"),
            (Words("gen(eration)? ?6|oras|xy"), "gen6"),
            (Words("gen(eration)? ?5|bw2?"), "gen5"),
            (Words("gen(eration)? ?4|dpp?|hgss"), "gen4"),
            (Words("gen(eration)? ?3|adv|rse"), "gen3"),
            (Words("gen(eration)? ?2|gsc"), "gen2"),
            (Words("gen(eration)? ?1|rby"), "gen1"),
        ];

        private static readonly Regex _oldGenerations = Words("old ?gens?|past gen(eration)?s");
        private static readonly Regex _nationalDex = Words("national ?dex|nat ?dex|nd|ndou");

        /// <summary>Other tiers a thread can mention: "adv-ou-tbc-round-7-uu-water-types", "registeel-gone-to-ru".</summary>
        private static readonly Regex _mentions = Words(@"\w+ \w+ types?|(gone|drop(s|ped)?|moved?|r[io]ses?|f[ae]lls?) (to|from) \w+");

        /// <summary>The words of a forum's name that say nothing about its format.</summary>
        private static readonly Regex _fillers = Words("archives?|tiering action|metagames?|discussion");

        /// <summary>National Dex tournaments ("ndpl", "ndwc") play its tiers side by side: their teams can be of any.</summary>
        private static readonly Regex _nationalDexTournaments = Words("(ss|sv)?nd[a-z]+|dump");

        [GeneratedRegex(@"^gen\d")]
        private static partial Regex CategoryGeneration();

        [GeneratedRegex(@"/threads/([^/]*?)(\.\d+)?(/|$)")]
        private static partial Regex ThreadName();

        [GeneratedRegex(@"[^\p{L}\p{N}]+")]
        private static partial Regex Separators();

        private static Regex Words(string names) => new($@"(?<= )({names}) ", RegexOptions.Compiled);

        /// <param name="forum">The forum's name after the generation of its category: "gen9Gen 8 National Dex".</param>
        public static string? Find(string forum, Team team)
        {
            var category = CategoryGeneration().Match(forum);
            var name = Read(forum[category.Length..]);
            var thread = Read(Uri.UnescapeDataString(ThreadName().Match(team.URL).Groups[1].Value));
            // A thread about old generations ("zu-old-gens-hub-sm-vr-update") holds several, even if it names one.
            if (!category.Success || thread.HasOtherFormat || thread.OldGenerations || thread.Generations.Count > 1)
            {
                return null;
            }

            var isAboutOneFormat = !name.HasOtherFormat && name.Rest.Length == 0 && (name.Formats.Count == 1 || (name.Formats.Count == 0 && name.NationalDex));
            if (!isAboutOneFormat && thread.Generations.Count == 0 && team.TeamTag?.Contains("Gen ") == true)
            {
                return team.TeamTag.ToLower().Replace(" ", "");
            }

            var (generation, format) = isAboutOneFormat ? FormatOfForum(category.Value, name, thread) : FormatOfThread(category.Value, name, thread);
            var nationalDex = name.NationalDex || thread.NationalDex;
            if (generation == null || format == null
                || !TeamContent.FitsGeneration(team.TeamString, generation, nationalDex)
                || (_formatsWithoutUbers.Contains(format) && TeamContent.IsOfUbers(team.TeamString)))
            {
                return null;
            }
            return nationalDex ? NationalDexFormat(format) is { } tier ? $"{generation}nationaldex{tier}" : null : generation + format;
        }

        private static (string? Generation, string? Format) FormatOfForum(string category, Naming name, Naming thread)
        {
            var format = name.Formats.FirstOrDefault() ?? "ou";
            if (name.NationalDex && format == "ou" && _nationalDexTournaments.IsMatch($" {thread.Rest} "))
            {
                return default;
            }
            // A thread about another tier is about that one ("sv-lc-uu" in "Little Cup"), but one about two has a format of its own.
            if (!thread.Formats.TrueForAll(other => other == format || (other.StartsWith("doubles") && format.StartsWith("doubles") && other != "doublesuu")))
            {
                if (thread.Formats.Count > 1) return default;
                format = thread.Formats[0];
            }

            // A thread names its generation in a forum for old ones ("adv-uu-resources" in "UU Past Generations"). The category's
            // generation is only right for a forum that names none: "gen9SS NatDex Archive" is about generation 8.
            return (thread.Generations.FirstOrDefault() ?? (name.OldGenerations ? null : name.Generations.FirstOrDefault() ?? category), format);
        }

        private static (string? Generation, string? Format) FormatOfThread(string category, Naming name, Naming thread)
        {
            var generation = thread.Generations.FirstOrDefault();
            if (generation == null && thread.NationalDex)
            {
                generation = name.Generations.FirstOrDefault() ?? category;
            }
            // Threads of a forum about a generation ("ADV", "BDSP Metagames") are about its OU unless they name another tier.
            var isAboutGeneration = name.Generations.Count == 1 && !name.NationalDex && !name.HasOtherFormat && name.Rest.Length == 0;
            return thread.Formats.Count switch
            {
                1 => (generation, thread.Formats[0]),
                0 when isAboutGeneration && !thread.NationalDex => (generation, "ou"),
                _ => default,
            };
        }

        /// <summary>What Showdown calls the formats of National Dex, null for those it does not have.</summary>
        private static string? NationalDexFormat(string format) => format switch
        {
            "ou" => "",
            "doublesou" => "doubles",
            "anythinggoes" => "ag",
            "balancedhackmons" => "bh",
            "almostanyability" or "godlygift" or "camomons" or "inheritance" or "purehackmons" => null,
            _ => format,
        };

        private sealed record Naming(List<string> Generations, List<string> Formats, bool NationalDex, bool HasOtherFormat, bool OldGenerations, string Rest);

        private static Naming Read(string text)
        {
            var rest = $" {Separators().Replace(text.ToLowerInvariant(), " ").Trim()} ";
            bool Take(Regex names)
            {
                var length = rest.Length;
                rest = names.Replace(rest, "");
                return rest.Length < length;
            }

            Take(_mentions);
            var oldGenerations = Take(_oldGenerations);
            var hasOtherFormat = Take(_otherFormats);
            var generations = _generations.Where(generation => Take(generation.Names)).Select(generation => generation.Generation).ToList();
            var nationalDex = Take(_nationalDex);
            var formats = _formats.Where(format => Take(format.Names)).Select(format => format.Format).ToList();
            Take(_fillers);
            return new Naming(generations, formats, nationalDex, hasOtherFormat, oldGenerations, rest.Trim());
        }
    }
}
