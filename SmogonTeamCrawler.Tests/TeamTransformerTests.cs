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

        private static string TierOf(string forumTier, string url, string teamTier = null)
        {
            var team = new Team("Garchomp @ Choice Scarf", 0, DateTime.Now, url, "Tester", "Resource") { TeamTier = teamTier };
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
            Assert.That(TierOf(forumTier, url), Is.EqualTo(expected));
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
