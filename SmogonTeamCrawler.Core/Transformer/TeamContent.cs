using System.Linq;
using System.Text.RegularExpressions;

namespace SmogonTeamCrawler.Core.Transformer
{
    /// <summary>Tells teams of other formats apart from those a forum is about, by what they hold.</summary>
    internal static partial class TeamContent
    {
        /// <summary>The Pokémon of generations 1 to 7 that Sword and Shield lack, also after their DLCs.</summary>
        private const string MissingInGen8 =
              "Weedle|Kakuna|Beedrill|Pidgey|Pidgeotto|Pidgeot|Rattata|Raticate|Spearow|Fearow|Ekans|Arbok|Paras|"
            + "Parasect|Venonat|Venomoth|Mankey|Primeape|Bellsprout|Weepinbell|Victreebel|Geodude|Graveler|Golem|Doduo|"
            + "Dodrio|Seel|Dewgong|Grimer|Muk|Drowzee|Hypno|Voltorb|Electrode|Chikorita|Bayleef|Meganium|Cyndaquil|"
            + "Quilava|Typhlosion|Totodile|Croconaw|Feraligatr|Sentret|Furret|Ledyba|Ledian|Spinarak|Ariados|Mareep|"
            + "Flaaffy|Ampharos|Hoppip|Skiploom|Jumpluff|Aipom|Sunkern|Sunflora|Yanma|Murkrow|Misdreavus|Unown|Girafarig|"
            + "Pineco|Forretress|Gligar|Snubbull|Granbull|Teddiursa|Ursaring|Slugma|Magcargo|Houndour|Houndoom|Phanpy|"
            + "Donphan|Stantler|Smeargle|Poochyena|Mightyena|Wurmple|Silcoon|Beautifly|Cascoon|Dustox|Taillow|Swellow|"
            + "Surskit|Masquerain|Shroomish|Breloom|Slakoth|Vigoroth|Slaking|Makuhita|Hariyama|Nosepass|Skitty|Delcatty|"
            + "Meditite|Medicham|Plusle|Minun|Volbeat|Illumise|Gulpin|Swalot|Numel|Camerupt|Spoink|Grumpig|Spinda|"
            + "Cacnea|Cacturne|Zangoose|Seviper|Castform|Kecleon|Shuppet|Banette|Tropius|Chimecho|Clamperl|Huntail|"
            + "Gorebyss|Luvdisc|Deoxys|Turtwig|Grotle|Torterra|Chimchar|Monferno|Infernape|Piplup|Prinplup|Empoleon|"
            + "Starly|Staravia|Staraptor|Bidoof|Bibarel|Kricketot|Kricketune|Cranidos|Rampardos|Shieldon|Bastiodon|Burmy|"
            + "Wormadam|Mothim|Pachirisu|Buizel|Floatzel|Ambipom|Mismagius|Honchkrow|Glameow|Purugly|Chingling|Chatot|"
            + "Carnivine|Finneon|Lumineon|Yanmega|Gliscor|Probopass|Phione|Manaphy|Darkrai|Shaymin|Arceus|Snivy|Servine|"
            + "Serperior|Tepig|Pignite|Emboar|Oshawott|Dewott|Samurott|Patrat|Watchog|Pansage|Simisage|Pansear|Simisear|"
            + "Panpour|Simipour|Blitzle|Zebstrika|Sewaddle|Swadloon|Leavanny|Ducklett|Swanna|Deerling|Sawsbuck|Alomomola|"
            + "Tynamo|Eelektrik|Eelektross|Meloetta|Chespin|Quilladin|Chesnaught|Fennekin|Braixen|Delphox|Froakie|"
            + "Frogadier|Greninja|Scatterbug|Spewpa|Vivillon|Litleo|Pyroar|Flabébé|Floette|Florges|Skiddo|Gogoat|"
            + "Furfrou|Hoopa|Pikipek|Trumbeak|Toucannon|Yungoos|Gumshoos|Crabrawler|Crabominable|Oricorio|Minior|Komala|"
            + "Bruxish";

        /// <summary>The Pokémon no game before Scarlet and Violet has, those of Legends: Arceus included.</summary>
        private const string NewInGen9 =
              "Wyrdeer|Kleavor|Ursaluna|Basculegion|Sneasler|Overqwil|Enamorus|Sprigatito|Floragato|Meowscarada|"
            + "Fuecoco|Crocalor|Skeledirge|Quaxly|Quaxwell|Quaquaval|Lechonk|Oinkologne|Tarountula|Spidops|Nymble|"
            + "Lokix|Pawmi|Pawmo|Pawmot|Tandemaus|Maushold|Fidough|Dachsbun|Smoliv|Dolliv|Arboliva|Squawkabilly|"
            + "Nacli|Naclstack|Garganacl|Charcadet|Armarouge|Ceruledge|Tadbulb|Bellibolt|Wattrel|Kilowattrel|"
            + "Maschiff|Mabosstiff|Shroodle|Grafaiai|Bramblin|Brambleghast|Toedscool|Toedscruel|Klawf|Capsakid|"
            + "Scovillain|Rellor|Rabsca|Flittle|Espathra|Tinkatink|Tinkatuff|Tinkaton|Wiglett|Wugtrio|Bombirdier|"
            + "Finizen|Palafin|Varoom|Revavroom|Cyclizar|Orthworm|Glimmet|Glimmora|Greavard|Houndstone|Flamigo|"
            + "Cetoddle|Cetitan|Veluza|Dondozo|Tatsugiri|Annihilape|Clodsire|Farigiraf|Dudunsparce|Kingambit|"
            + "Great Tusk|Scream Tail|Brute Bonnet|Flutter Mane|Slither Wing|Sandy Shocks|Iron Treads|Iron Bundle|Iron Hands|"
            + "Iron Jugulis|Iron Moth|Iron Thorns|Frigibax|Arctibax|Baxcalibur|Gimmighoul|Gholdengo|Wo-Chien|"
            + "Chien-Pao|Ting-Lu|Chi-Yu|Roaring Moon|Iron Valiant|Koraidon|Miraidon|Walking Wake|Iron Leaves|Dipplin|"
            + "Poltchageist|Sinistcha|Okidogi|Munkidori|Fezandipiti|Ogerpon|Archaludon|Hydrapple|Gouging Fire|"
            + "Raging Bolt|Iron Boulder|Iron Crown|Terapagos|Pecharunt";

        [GeneratedRegex("^Tera Type:|^(.*\\()?(" + NewInGen9 + @"|[\w'’]+-(Hisui|Paldea\S*))(-[\w-]+)?\)?( \([MF]\))? *(@|$)", RegexOptions.Multiline)]
        private static partial Regex OnlyInGen9();

        [GeneratedRegex(@"^(.*\()?(" + MissingInGen8 + @")(-[\w-]+)?\)?( \([MF]\))? *(@|$)", RegexOptions.Multiline)]
        private static partial Regex PokemonMissingInGen8();

        // Mega Evolutions, moves, Mega Stones, Z-Crystals and gems that are gone since generation 8
        [GeneratedRegex(@"-(Mega|Primal)\b|^- ?(Hidden Power|Pursuit|Return|Frustration)\b"
            + @"|@ *(?! |Eviolite)[\w'’ -]+(ite( [XY])?|ium Z) *$|@ *(?!Normal)\w+ Gem *$", RegexOptions.Multiline)]
        private static partial Regex GoneSinceGen8();

        // Legendary Pokémon that are in Ubers in every generation
        [GeneratedRegex(@"^(.*\()?(Mewtwo|Lugia|Ho-Oh|Kyogre|Groudon|Rayquaza|Dialga|Palkia|Giratina|Arceus|Reshiram|Zekrom|Xerneas|Yveltal"
            + @"|Solgaleo|Lunala|Necrozma-D\w+|Zacian|Zamazenta-Crowned|Eternatus|Calyrex-\w+|Koraidon|Miraidon)(-[\w-]+)?\)?( \([MF]\))? *(@|$)", RegexOptions.Multiline)]
        private static partial Regex UbersPokemon();

        /// <summary>Whether a team is one of Ubers or the like, which tournaments of a lower tier can play as well.</summary>
        public static bool IsOfUbers(string teamText) => UbersPokemon().Matches(teamText.Replace("\r", "")).Skip(1).Any();

        [GeneratedRegex("^(Ability|Trait):", RegexOptions.Multiline)]
        private static partial Regex Abilities();

        /// <summary>
        /// Whether a text is a team and can be of a generation ("gen8", "gen8bdsp"). Pokémon have abilities since generation 3.
        /// Teams of generation 9 show it by a Tera Type or, where Terastallization is banned, by a Pokémon. What later games
        /// lack tells old teams apart, except in National Dex, which has it all.
        /// </summary>
        public static bool FitsGeneration(string teamText, string generation, bool nationalDex)
        {
            var number = generation[3] - '0';
            var text = teamText.Replace("\r", "");
            if (OnlyInGen9().IsMatch(text) != (number == 9) || (number > 2 && generation != "gen7letsgo" && !Abilities().IsMatch(text)))
            {
                return false;
            }
            return nationalDex || number < 8 || generation == "gen8bdsp"
                || (!GoneSinceGen8().IsMatch(text) && (number > 8 || !PokemonMissingInGen8().IsMatch(text)));
        }
    }
}
