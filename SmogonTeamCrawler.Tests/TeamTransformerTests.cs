using NUnit.Framework;
using SmogonTeamCrawler.Core.Data;
using SmogonTeamCrawler.Core.Transformer;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SmogonTeamCrawler.Tests
{
    [TestFixture]
    public class TeamTransformerTests
    {
        private const string Threads = "https://www.smogon.com/forums/threads/";

        private const string Gen9Set = "Garchomp @ Choice Scarf  \nAbility: Rough Skin  \nTera Type: Steel  \nJolly Nature  \n- Outrage  \n";
        private const string Gen8Set = "Garchomp @ Choice Scarf  \nAbility: Rough Skin  \nJolly Nature  \n- Outrage  \n";

        private static string TierOf(string forumTier, string url, string teamTier = null, string teamText = "Garchomp @ Choice Scarf")
        {
            var team = new Team(teamText, 0, DateTime.Now, url, "Tester", "Resource") { TeamTier = teamTier };
            var byTier = new TeamTransformer().CreateTeamsByTiers(
                new Dictionary<string, ICollection<Team>> { [forumTier] = [team] },
                new Dictionary<string, ICollection<Team>>());
            return byTier.Single().Key;
        }

        // Pokémon Champions has its own formats on Showdown: "[Gen 9 Champions] OU" is gen9championsou.
        [TestCase("gen9Champions", Threads + "champions-ou-sample-teams.3783102/page-2#post-10770001", "[gen9championsou]")]
        [TestCase("gen9Champions", Threads + "champions-uu-metagame-discussion-october-shifts-131.3781741/", "[gen9championsuu]")]
        [TestCase("gen9Champions", Threads + "champions-uu-thank-you-for-playing.3790000/", "[gen9championsuu]")]
        [TestCase("gen9Champions", Threads + "post-champl-i-thread.3789589/", "[gen9championsou]")]
        [TestCase("gen9Champions Archive", Threads + "np-thunder-champions-ou-suspect-test.3788759/", "[gen9championsou]")]
        [TestCase("gen9Champions Archive", Threads + "mega-greninja.3780432/", "[gen9championsou]")]
        public void ChampionsForums_GetTheChampionsFormats(string forumTier, string url, string expected)
        {
            Assert.That(TierOf(forumTier, url), Is.EqualTo(expected));
        }

        [Test]
        public void ChampionsForums_KeepTheFormatOfAShowdownTeamLink()
        {
            Assert.That(TierOf("gen9Champions", Threads + "champions-ou-team-bazaar.3791153/", "gen9championsuu"), Is.EqualTo("[gen9championsuu]"));
        }

        [TestCase("gen9OverUsed", Threads + "smogon-champions-league-sv-ou-teams.3700000/", "[gen9ou]")]
        [TestCase("gen9UnderUsed", Threads + "uu-sample-teams.3710000/", "[gen9uu]")]
        public void OtherForums_KeepTheirFormats(string forumTier, string url, string expected)
        {
            Assert.That(TierOf(forumTier, url, teamText: Gen9Set), Is.EqualTo(expected));
        }

        // The forum's name holds the tier, the thread's URL none
        [TestCase("gen9Gen 9 OU Archive", "teams-of-the-week.3712009/page-2#post-9704809", Gen9Set, "[gen9ou]")]
        [TestCase("gen9Gen 9 OU Tiering Action", "roaring-moon-retest-%E2%80%94-qualified-discussion.3790621/", Gen9Set, "[gen9ou]")]
        [TestCase("gen9Gen 9 RU Archive", "rupl-xii-team-dump.3765307/", Gen9Set, "[gen9ru]")]
        [TestCase("gen9NU Archive", "sample-teams-d.3730216/", Gen9Set, "[gen9nu]")]
        [TestCase("gen9DOU Archive", "doubles-community-spotlight-12-madaraaaa.3718061/", Gen9Set, "[gen9doublesou]")]
        [TestCase("gen9Anything Goes", "ag-sample-teams-dlc-2.3727176/", Gen9Set, "[gen9anythinggoes]")]
        [TestCase("gen9Almost Any Ability", "almost-any-ability.3710568/", Gen9Set, "[gen9almostanyability]")]
        [TestCase("gen9National Dex", "natdex-ou-teambuilding-competition-v2-cycle-24-victini.3755828/", Gen9Set, "[gen9nationaldex]")]
        [TestCase("gen9National Dex", "svnd-sample-teams.3792180/", Gen8Set + "\nGreat Tusk @ Leftovers  \nAbility: Protosynthesis  \n", "[gen9nationaldex]")]
        [TestCase("gen9ZU Archive", "sample-teams-d.3730216/", Gen8Set + "\nExit (Electrode-Hisui) @ Leftovers  \nAbility: Static  \n", "[gen9zu]")]
        [TestCase("gen8SS UU", "player-interview-1-vivalospride.3658600/", Gen8Set, "[gen8uu]")]
        [TestCase("gen8Gen 8 UU Archive", "secret-santa.3658527/", Gen8Set, "[gen8uu]")]
        [TestCase("gen8SS LC", "swsh-lc-team-bazaar.3660463/", Gen8Set, "[gen8lc]")]
        [TestCase("gen9SS NatDex Archive", "teams-of-the-week.3700000/", Gen8Set, "[gen8nationaldex]")]
        [TestCase("gen9NU Oldgens", "usum-nu-resources.3730730/", Gen8Set, "[gen7nu]")]
        public void ForumsNamedAfterATier_GiveIt(string forumTier, string thread, string teamText, string expected)
        {
            Assert.That(TierOf(forumTier, Threads + thread, teamText: teamText), Is.EqualTo(expected));
        }

        // The forum's name wins over the URL, which has "sv" for every tier of the generation
        [TestCase("gen9SV LC Archive", "sv-lc-sample-teams-old.3712989/", Gen9Set, "[gen9lc]")]
        [TestCase("gen9National Dex Archive", "sv-national-dex-suspect-21-black-dog.3777963/", Gen9Set, "[gen9nationaldex]")]
        [TestCase("gen9Gen 8 National Dex", "ss-national-dex-ou-team-bazaar.3658452/", Gen8Set, "[gen8nationaldex]")]
        [TestCase("gen9National Dex Doubles Archive", "national-dex-dou-teambuilding-competition.3721700/", Gen9Set, "[gen9nationaldexdoubles]")]
        [TestCase("gen9Ubers UU Archive", "sv-ubers-uu-team-bazaar.3731803/", Gen9Set, "[gen9ubersuu]")]
        [TestCase("gen9NU Archive", "np-stage-15-labyrinth-registeel-gone-to-ru.3757540/", Gen9Set, "[gen9nu]")]
        // Forums for old generations, and threads about another tier
        [TestCase("gen9Doubles OU Oldgens", "xy-doubles-ou-vr-post-2-samples-post-3.3606255/", Gen8Set, "[gen6doublesou]")]
        [TestCase("gen9Little Cup", "sv-lc-uu-metagame-resource-and-discussion-thread.3711750/", Gen9Set, "[gen9lcuu]")]
        [TestCase("gen8SS LC", "swsh-lcuu-metagame-discussion-thread.3660866/", Gen8Set, "[gen8lcuu]")]
        [TestCase("gen8SS AG", "national-dex-ag-team-bazaar.3658537/", Gen8Set, "[gen8nationaldexag]")]
        public void ForumsNamedAfterATier_WinOverTheUrl(string forumTier, string thread, string teamText, string expected)
        {
            Assert.That(TierOf(forumTier, Threads + thread, teamText: teamText), Is.EqualTo(expected));
        }

        // In a forum without a single tier the URL names it
        [TestCase("gen8ADV Lower Tiers", "adv-little-cup.3722418/", "[gen3lc]")]
        [TestCase("gen8ADV Tournament Archive", "adv-ou-tbc-round-7-uu-water-types.3700000/", "[gen3ou]")]
        [TestCase("gen8ADV", "simple-questions.3666644/", "")]
        [TestCase("gen8ADV Lower Tiers", "adv-uubl.3652530/", "")]
        [TestCase("gen9Gen 9 UU Archive", "gsc-uubl-tournament-3-won-by-beeorsomething.3720248/", "")]
        [TestCase("gen8DPP Lower Tiers", "dp-p-overused.3749618/", "")]
        [TestCase("gen9Other Metagames", "usum-pure-hackmons.3734057/", "[gen7purehackmons]")]
        public void OtherForums_GetTheTierOfTheUrl(string forumTier, string thread, string expected)
        {
            Assert.That(TierOf(forumTier, Threads + thread, teamText: Gen8Set), Is.EqualTo(expected));
        }

        [Test]
        public void ForumsNamedAfterATier_LoseToAShowdownTeamLink()
        {
            Assert.That(TierOf("gen9SV LC Archive", Threads + "sv-lc-sample-teams-old.3712989/", "gen9nfe", Gen9Set), Is.EqualTo("[gen9nfe]"));
        }

        // No single tier in the name
        [TestCase("gen9SV Other Metagames", "shared-power.3711011/", Gen9Set)]
        [TestCase("gen9OM Archive", "camomons.3711340/", Gen9Set)]
        [TestCase("gen9NatDex Other Tiers Archive", "mausehold-sweep.3730880/", Gen9Set)]
        [TestCase("gen9Pet Mods", "team-dump.3711011/", Gen9Set)]
        [TestCase("gen9Other", "vgc-2026-ou-teams.3711011/", Gen9Set)]
        [TestCase("gen9OM Mashups", "sv-pokebilities-aaa.3751848/", Gen9Set)]
        [TestCase("gen9ZeroUsed", "zu-old-gens-hub-sm-vr-update.3646944/", Gen8Set)]
        [TestCase("gen9Monotype Other Metagames", "monotype-ubers.3740960/", Gen9Set)]
        [TestCase("gen8ADV Archive", "team-dump.3654833/", Gen8Set)]
        // Threads about old generations or another format
        [TestCase("gen9Gen 9 RU Archive", "ru-old-gens-hub-mkiii-now-with-more-help.3717594/", Gen9Set)]
        [TestCase("gen9UU Past Generations", "simple-questions.3666644/", Gen9Set)]
        [TestCase("gen9Almost Any Ability", "almost-any-ability-uu.3770034/", Gen9Set)]
        [TestCase("gen8SS AG", "ndag-teambuilding-competition-week-2-yveltal.3700436/", Gen8Set)]
        // National Dex tournaments play all of its tiers
        [TestCase("gen9National Dex Archive", "ndpl-vi-set-team-dump-thread.3772676/", Gen9Set)]
        // Teams of other generations in the team dump of a tournament, and text that is no team
        [TestCase("gen9NU Archive", "nupl-xiv-team-dump.3783957/", Gen8Set)]
        [TestCase("gen8SS NU", "nupl-x-team-set-dump.3704222/", Gen9Set)]
        [TestCase("gen8SS NU", "nupl-x-team-set-dump.3704222/", Gen8Set + "\nKleavor @ Leftovers  \nAbility: Sharpness  \n")]
        [TestCase("gen8SS NU", "nupl-x-team-set-dump.3704222/", "Scyther @ Flying Gem  \nAbility: Technician  \n- Acrobatics  \n")]
        [TestCase("gen8SS NU", "nupl-x-team-set-dump.3704222/", "Steelix @ Steelixite  \nAbility: Sturdy  \n- Toxic  \n")]
        [TestCase("gen8SS NU", "nupl-x-team-set-dump.3704222/", "Cloak (Wormadam-Trash) (F) @ Leftovers  \nAbility: Overcoat  \n- Toxic  \n")]
        [TestCase("gen8SS NU", "nupl-x-team-set-dump.3704222/", "Rotom-Frost @ Leftovers  \nAbility: Levitate  \n- Hidden Power [Fire]  \n")]
        [TestCase("gen9NFE Archive", "nfepl-vii-post-tournament-thread.3750793/", Gen9Set + "\nGurdurr @ Fightinium Z  \nAbility: Guts  \n")]
        [TestCase("gen9Gen 9 UU Archive", "uupl-xiii-team-and-set-dump.3764217/", Gen9Set + "\nArceus-Ice @ Icicle Plate  \nAbility: Multitype  \n\nGiratina @ Leftovers  \n")]
        [TestCase("gen8SS AG", "crown-tundra-ag-speculation-thread.3670629/", "Armor Tutors:\n- Grassy Glide\n")]
        public void OtherTeams_GetNoTier(string forumTier, string thread, string teamText)
        {
            Assert.That(TierOf(forumTier, Threads + thread, teamText: teamText), Is.Empty);
        }

        [Test]
        public void ForumsNamedAfterATier_KeepPokemonAndItemsOfGeneration8()
        {
            var text = Gen8Set + "\nPorygon2 @ Eviolite  \nAbility: Trace  \n- Recover  \n\nSlowbro-Galar @ Normal Gem  \nAbility: Regenerator  \n- Knock Off  \n";

            Assert.That(TierOf("gen8SS NU", Threads + "nupl-x-team-set-dump.3704222/", teamText: text), Is.EqualTo("[gen8nu]"));
        }

        private static string OutputOf(string teamText) => new TeamTransformer().Transform(
            new Dictionary<string, ICollection<Team>> { ["gen8SS NU"] = [new Team(teamText, 0, DateTime.Now, Threads + "nu.3665871/page-9#post-8583029", "Tester", "")] },
            new Dictionary<string, ICollection<Team>>())["importable"];

        private static string Set(string name) =>
            $"{name} @ Leftovers  \nAbility: Pressure  \nEVs: 252 HP / 4 Def / 252 SpD  \nCalm Nature  \n- Roost  \n- Protect / Toxic  ";

        private static readonly string[] Names = ["Ninjask", "Birb2 (Unfezant) (M)", "Farfetch’d-Galar", "Decidueye", "Lanturn", "Wartortle"];

        private const string Comment = "Faithfully supporting Ninjask from day 1, it&#039;s Lanturn. Good luck taking momentum.";

        private static string TeamText(IEnumerable<string> sets) => string.Join("\n\n", sets) + "\n";

        [Test]
        public void LongComments_AreLeftOut_AndTheTeamStays()
        {
            // Above the team, under its Pokémon with and without an empty line, and as a list (post 8583029)
            var sets = Names.Select(name => Set(name)).ToList();
            var text = Comment + "\n\nThe team:\n" + sets[0] + "\n" + Comment + "\nL E E K.\n" + sets[1] + "\n\n" + Comment + "\n\n" + sets[2]
                + "\n- Roost\n- U-turn\n- " + Comment + "\n- Nice STABs.\n\n" + TeamText(sets.Skip(3)) + "\n" + Comment;

            var expected = sets.Select(set => set.Replace(" / Toxic  ", " ")).ToList();
            expected[2] += "\n- Roost\n- U-turn";
            Assert.That(OutputOf(text), Does.EndWith(" ===\n\n" + TeamText(expected) + "\n\n\n\n"));
        }

        [Test]
        public void FullEvs_AreNoComment()
        {
            // 61 characters, and two spaces at the end as in every line of a paste
            var text = TeamText(Names.Select(name => Set(name).Replace("252 HP / 4 Def / 252 SpD", "252 HP / 252 Atk / 252 Def / 252 SpA / 252 SpD / 252 Spe")));

            Assert.That(OutputOf(text), Does.EndWith(" ===\n\n" + text.Replace(" / Toxic  ", " ") + "\n\n\n\n"));
        }

        [Test]
        public void LongLinesOfASet_Stay()
        {
            const string name = "John Peters, You Know, the Farmer (Trevenant) (M) @ Sitrus Berry";
            var sets = Names.Select(one => Set(one)).ToList();
            sets[1] = Set("x").Replace("x @ Leftovers  ", name);
            sets[2] = sets[2].Replace("252 SpD  ", "252 SpD  (12 of them always survive a Water Shuriken of Greninja)");

            Assert.That(OutputOf(TeamText(sets)), Does.Contain("\n\n" + name + "\nAbility: Pressure").And.Contain("252 SpD\nCalm Nature"));
        }

        [TestCase("Ability: Pressure", "Trait: Pressure")]
        [TestCase("Calm Nature", "Calm / Bold Nature")]
        [TestCase("Calm Nature", "Nature: Calm")]
        public void OtherSpellings_StayPartOfTheSet(string line, string other)
        {
            // None of them is the name of the next Pokémon.
            var text = TeamText(Names.Select(name => Set(name).Replace(line, other)));

            Assert.That(OutputOf(text + "\n" + Comment), Does.EndWith(" ===\n\n" + text.Replace(" / Toxic  ", " ") + "\n\n\n\n"));
        }

        [TestCase("Tapu Fini", "Tapu Fini", "Tapu Fini", "Aromatisse", "Aromatisse", "Celesteela", TestName = "Sets to choose from")]
        [TestCase("Ninjask", "Unfezant", "Decidueye", "Lanturn", "Wartortle", TestName = "Five sets")]
        [TestCase("Ninjask", "Unfezant", "Decidueye", "Lanturn", "Wartortle", "Gloom", "Persian", TestName = "Seven sets")]
        public void TextWithSets_IsNoTeam(params string[] names)
        {
            Assert.That(OutputOf(Comment + "\n\n" + TeamText(names.Select(name => Set(name)))), Is.Empty);
        }

        [Test]
        public void SetWithoutName_IsNoTeam()
        {
            // The name is missing, the text above is none
            var sets = Names.Select(name => Set(name)).ToList();
            var nameless = sets[0][sets[0].IndexOf('\n')..];

            Assert.Multiple(() =>
            {
                Assert.That(OutputOf(TeamText(sets.Skip(1).Prepend(Comment + nameless))), Is.Empty);
                Assert.That(OutputOf(TeamText(sets.Skip(1).Prepend(Comment + "\n" + nameless))), Is.Empty);
            });
        }
    }
}
