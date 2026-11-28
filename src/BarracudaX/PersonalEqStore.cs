using System.IO;
using System.Text.Json;

namespace BarracudaX;

public sealed record PersonalEqState(int[] Bands, string? ActivePreset);

public sealed class PersonalEqStore(string? path = null)
{
    private PersonalEqState? memory;

    public static PersonalEqStore ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BarracudaX", "personal-eq.json"));

    public PersonalEqState? Load()
    {
        try
        {
            var state = path is null ? memory : JsonSerializer.Deserialize<PersonalEqState>(File.ReadAllText(path));
            if (state?.Bands is null) return null;
            Settings.Encode("bands", state.Bands);
            return new(state.Bands.ToArray(), EqPresets.All.Any(p => p.Name == state.ActivePreset) ? state.ActivePreset : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or HeadsetException or ArgumentException)
        {
            return null;
        }
    }

    public void Save(int[] bands, string? activePreset)
    {
        Settings.Encode("bands", bands);
        var state = new PersonalEqState(bands.ToArray(), activePreset);
        if (path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(state));
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        memory = state;
    }
}
