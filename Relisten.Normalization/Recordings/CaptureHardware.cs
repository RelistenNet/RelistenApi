using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

/// Identify hardware in a capture path. A recorder can accept both line and
/// microphone inputs, so a model number alone says nothing about the feed.
internal static partial class CaptureHardware
{
    private const RegexOptions Options =
        RegexOptions.IgnoreCase
        | RegexOptions.CultureInvariant
        | RegexOptions.IgnorePatternWhitespace;

    public static bool HasEquipment(string text) =>
        (Model().IsMatch(text) || HasNamedDevice(text)) && !UnknownGear().IsMatch(text);

    // A number like V2 is plausible in a rig but cannot on its own
    // distinguish a preamp from a song title.
    public static bool HasNamedDevice(string text) =>
        Microphone().IsMatch(text) || Console().IsMatch(text) || Device().IsMatch(text);

    public static bool HasMicrophones(string text) =>
        Microphone().IsMatch(text) || Array().IsMatch(text);

    public static bool HasConsole(string text) => Console().IsMatch(text);

    // Avoid equating "SD cards" with short forms of cardioid. The
    // abbreviation needs an array configuration, a pair or capsules.
    [GeneratedRegex(
        @"\b(?:
            mics? | microphones? | condensers? | (?:hyper|super|sub)?cardi?oi?ds? | omnis? | binaurals? | shotguns? |
            ortf | blumlein | windscreens? | x[/-]?y |
            cards?\s+(?:caps?|pair) | cards?\s*[,/]\s*(?:din|pas|nos|xy|ortf) |
            (?:mic|microphone|stereo)\s+pair
        )\b",
        Options,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Array();

    // Church Audio makes both microphones (CA-11, CA-14) and inline
    // preamps (CA-9xxx). Only the microphones establish a room feed.
    [GeneratedRegex(
        @"\b(?:
            m[ -]audio\s+pulsar | pzm | schoeps\w* | neumann\w* | sennheiser | csb | giant\ squids? |
            adk\s+tl | behringer\s+[bc]-?[123]s? | blue\s+mikey | sanken\s+cos |
            marantz\s+em-\d+ | sp-spsm\d+ | cos-\d+(?:pt)? | audix\s+mikes? |
            oktava | mbho\w* | audio[ -]?technica | microtech\s+gefell |
            (?:church\s+audio\s+)?ca[ -]?(?:11|14)[co]?s? | church\s+audio\s+(?:stealth|cards?|omnis?) |
            shure\s+movemic | st-?\d+\s+soundfield | golden\s+age\s+fc\d+ |
            akg | nak(?:amichi)?\s*(?:cm[ -]?)?(?:100|300|700)(?:s|cp\d+)? |
            (?: akg | dpa | shure | beyer(?:dynamic)? | senn | telefunken | b&k |
                earthworks? | adk | rode | audix | line\s+audio | peluso | milab |
                superlux | (?:microtech\s+)?gefell | sonic\s+studios | mg | ecm |
                microtech | soundfield | studio\s+projects | lewitt | josephson |
                busman | samson | panasonic\s+wm | studer\s+sks | berliner\s+cm
            )\.?\s*[-a-z]{0,5}\s*[- ]?\d{1,4}\w* |
            (?:cmc|ccm|mk|km|ck|mkh|tlm|bsc|se|spc)[ -]?\d{1,4}[a-z]* |
            at[ -]?\d{3,4}[a-z]*
        )\b",
        Options,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Microphone();

    [GeneratedRegex(
        @"\b(?: (?:mixing|foh|digital)\s+(?:console|desk) |
            (?:midas|behringer)\s+[xm]32\w* |
            avid\s+(?:digidesign\s+)?(?:venue|s\d+l) )\b",
        Options,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Console();

    [GeneratedRegex(
        @"\b(?:
            (?!(?:ch|channel|dat|cd|flac|mp|wav|shn|set|disc|source|sbd|aud|track|d|t|h|f|x)\d)
            [a-z]{1,12}[-_]?\d{1,5}[a-z0-9]*
        )\b",
        Options,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Model();

    [GeneratedRegex(
        @"\b(?:akg|dpa|nak(?:amichi)?|sennheiser|sony|shure|b&k|sound\s+devices|zoom(?:\s+handy)?|tascam|marantz)
            \s+[a-z-]*\s*\d{1,4}\w*\b",
        Options,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Device();

    [GeneratedRegex(
        @"\b(?:unknown|unspecified|unidentified)\s+(?:mic|gear|equipment|gen\b|generation)
        |\b(?:maxell|tdk)\b(?!.*>)",
        Options,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex UnknownGear();
}
