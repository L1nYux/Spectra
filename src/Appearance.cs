using System;
using System.IO;

namespace L1nyux {
public enum OpticsLevel { Full, Focus, Quiet }

public sealed class AppearanceSettings {
    public string DarkPreset { get; set; }
    public string LightPreset { get; set; }
    public string Optics { get; set; }

    public AppearanceSettings() {
        DarkPreset="obsidian";
        LightPreset="crystal";
        Optics="full";
    }

    public OpticsLevel EffectiveOptics() {
        if(String.Equals(Optics,"quiet",StringComparison.OrdinalIgnoreCase)) return OpticsLevel.Quiet;
        if(String.Equals(Optics,"focus",StringComparison.OrdinalIgnoreCase)) return OpticsLevel.Focus;
        return OpticsLevel.Full;
    }

    public string EffectiveDarkPreset() {
        return String.Equals(DarkPreset,"warm",StringComparison.OrdinalIgnoreCase)?"warm":"obsidian";
    }

    public string EffectiveLightPreset() {
        return String.Equals(LightPreset,"alabaster",StringComparison.OrdinalIgnoreCase)?"alabaster":"crystal";
    }

    static string SettingsPath {
        get { return Path.Combine(Path.GetDirectoryName(Store.DirectoryFor(Space.Local)),"appearance.json"); }
    }

    public static AppearanceSettings Load() {
        try {
            string path=SettingsPath;
            if(!File.Exists(path)) return new AppearanceSettings();
            var loaded=Store.Json().Deserialize<AppearanceSettings>(File.ReadAllText(path));
            return loaded??new AppearanceSettings();
        } catch(Exception) {
            return new AppearanceSettings();
        }
    }

    public static void Save(AppearanceSettings settings) {
        if(settings==null) settings=new AppearanceSettings();
        try {
            Store.WriteFile(SettingsPath,Store.Json().Serialize(settings));
        } catch(Exception) {}
    }
}
}
