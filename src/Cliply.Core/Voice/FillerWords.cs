namespace Cliply.Core.Voice;

/// <summary>
/// Frequent everyday and gaming words per language. They are added to the recognition grammar as
/// competitors ("garbage model"): ordinary speech is matched to these words instead of being forced
/// onto a command phrase. This keeps recognition cheap (grammar-restricted) while avoiding false triggers.
/// </summary>
internal static class FillerWords
{
    public static IReadOnlyList<string> For(string language) => language switch
    {
        "de" => German,
        "en" => English,
        _ => [],
    };

    /// <summary>Sound-alikes of typical command words (they differ only in one consonant or vowel).</summary>
    private static readonly Dictionary<string, string[]> SoundAlikes = new()
    {
        ["clip"] = ["click", "flick", "kick", "flip", "slip", "chip", "clap"],
        ["save"] = ["safe", "say", "same", "shave"],
        ["record"] = ["reckon", "recall"],
    };

    /// <summary>
    /// Multi-word phrases with one command word replaced by a sound-alike ("clip that" → "click that"). Used as
    /// competing grammar entries so that such everyday phrases are not forced onto the command.
    /// </summary>
    public static IEnumerable<string> Decoys(string phrase, string language)
    {
        var words = phrase.Split(' ');
        if (words.Length < 2 || language != "en") yield break;
        for (int i = 0; i < words.Length; i++)
        {
            if (!SoundAlikes.TryGetValue(words[i], out var alikes)) continue;
            foreach (var alike in alikes)
            {
                var copy = (string[])words.Clone();
                copy[i] = alike;
                yield return string.Join(' ', copy);
            }
        }
    }

    private static readonly string[] German = (
        "der die das den dem des ein eine einer einen einem und oder aber nicht kein keine ich du er sie es wir ihr " +
        "mich mir dich dir uns euch sein seine ihre mein meine dein deine ist bin bist sind war waren hat habe hast haben " +
        "hatte wird werden wurde kann kannst können muss müssen soll sollen will wollen mal noch schon jetzt hier da dort " +
        "so wie was wer wo wann warum wieso weil wenn dann denn doch auch nur sehr gut schlecht ja nein okay genau richtig " +
        "falsch mit ohne für von zu zum zur im in am an auf aus bei nach vor über unter hinter neben zwischen gegen " +
        "heute morgen gestern abend nacht tag woche immer nie oft gleich bald wieder weiter zurück links rechts oben unten " +
        "vorne hinten mitte schnell langsam achtung vorsicht hilfe gegner team freunde runde spiel spielen gewonnen verloren " +
        "kommen komm geh gehen laufen rennen schiessen schießen nachladen munition waffe granate schild heilen leben tot " +
        "drei zwei eins vier fünf sechs sieben acht neun zehn hundert alle alles nichts etwas viel wenig mehr weniger " +
        "gross groß klein neu alt lang kurz hoch tief nah weit hallo danke bitte tschüss sorry nice krass geil cool " +
        "essen trinken schlafen arbeit schule haus auto wasser zeit geld leute mann frau kind mutter vater bruder " +
        "machen mache macht gemacht sagen sagt gesagt sehen siehst gesehen wissen weiss weiß glaube denke meine " +
        "halt warte warten stop stopp los weg raus rein drauf drüber runter rauf hey yo oh ah ach mist scheisse " +
        // more game words; no "…ball" sports here: as equally weighted entries they steal "Fussball" (tested)
        "ball bälle spieler tor tore treffer schuss").Split(' ');

    private static readonly string[] English = (
        "the a an and or but not no yes yeah okay ok i you he she it we they me him her us them my your his its our their " +
        "is am are was were be been being have has had do does did will would can could should must may might shall " +
        "this that these those there here where when why what who how which all some any none every much many more most " +
        "very really just only also too so then than now later today tomorrow yesterday night day time again always never " +
        "in on at to for from with without of off out up down over under left right top bottom front back mid middle " +
        "go going went come coming get got take make made say said see look know think want need like let lets " +
        "push rotate heal low one two three four five six seven eight nine ten hundred enemy enemies team round game " +
        "win won lose lost kill killed dead alive shoot shot reload ammo gun rifle sniper smoke flash nade grenade shield " +
        "site spike bomb plant defuse rush hold wait stop go fast slow careful watch behind above below near far " +
        "hello hi hey thanks thank please sorry nice good bad great cool wow oh ah damn god my what " +
        "eat drink sleep work school house car water money people man woman friend friends buy sell play playing " +
        "close open round rounds match last first next other another same different big small new old long short " +
        // sound-alikes of the default command "clip that" (without them e.g. "click that" or "clean that up" is
        // forced onto the command) and more in-game chatter
        "click clicked clicking clicks clean cleaned clear cleared flick flicked flip flipped quick kick kicked pick " +
        "picked lick chip slip trip grip clap clutch clutched glitch keep kept cheap clue clips clipped clipping " +
        "bro dude guys guy man gonna wanna gotta cannot dont didnt its im thats whats lets insane crazy sick clutch " +
        "ace headshot head body spray peek wide trade traded entry flank camp lag ping util ult ability ready " +
        "sorry mate team tag back one more almost nearly literally actually honestly seriously unbelievable").Split(' ');
}
