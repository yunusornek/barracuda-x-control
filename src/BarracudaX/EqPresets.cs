namespace BarracudaX;

public sealed record EqPreset(string Name, string Description, IReadOnlyList<int> Bands);

public static class EqPresets
{
    // Relative headset steps, not dB. Moderate boosts and broad cuts avoid
    // aggressive tonal changes; these are voicings, not measured correction.
    // Band order: 31, 63, 125, 250, 500, 1k, 2k, 4k, 8k, 16k Hz.
    public static IReadOnlyList<EqPreset> All { get; } = Array.AsReadOnly(new[]
    {
        Create("Doğal", "Daha sakin bas, hafif vokal açıklığı.", [-1, -1, -2, -1, 0, 0, 1, 0, -1, -1]),
        Create("Vokal", "Konuşma ve vokalleri öne çıkarır.", [-3, -2, -2, -1, 0, 1, 2, 1, 0, -1]),
        Create("Bas+", "Derin bas; orta frekanslarda daha az yoğunluk.", [2, 2, 1, 0, -1, -1, 0, 0, -1, -1]),
        Create("FPS", "Daha az bas, ayrıntılara odaklı üst ortalar.", [-3, -3, -2, -1, 0, 1, 1, 2, 1, -1]),
        Create("Sinema", "Dolgun alt frekanslar, daha belirgin diyalog.", [1, 2, 1, -1, -1, 0, 1, 1, 0, -1])
    });

    private static EqPreset Create(string name, string description, int[] bands) =>
        new(name, description, Array.AsReadOnly(bands));
}
