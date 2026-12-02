using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace L1nyux {
public static class UiChrome {
    public static readonly FontFamily BodyFont=new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    public static readonly FontFamily MonoFont=new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI");

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd,int attr,ref int attrValue,int attrSize);

    static readonly object iconLock=new object();
    static ImageSource cachedIcon;
    static bool iconLoaded;
    public static AppearanceSettings ActiveAppearance=new AppearanceSettings();

    static readonly Dictionary<string,Brush> brushes=new Dictionary<string,Brush>(StringComparer.OrdinalIgnoreCase);
    [ThreadStatic] static ResourceDictionary dialogTheme;
    public static Brush Ink(string hex) {
        lock(brushes) {
            Brush brush;
            if(brushes.TryGetValue(hex,out brush))return brush;
            brush=(SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            brush.Freeze();brushes.Add(hex,brush);return brush;
        }
    }

    public static void ApplyNativeTitleBar(Window window,bool dark) {
        if(window==null) return;
        try {
            var hwnd=new WindowInteropHelper(window).Handle;
            if(hwnd==IntPtr.Zero) return;
            int val=dark?1:0;
            if(DwmSetWindowAttribute(hwnd,20,ref val,sizeof(int))!=0)
                DwmSetWindowAttribute(hwnd,19,ref val,sizeof(int));
        } catch(Exception) {}
    }

    public static void ApplyAppIcon(Window window) {
        if(window==null) return;
        lock(iconLock) {
            if(!iconLoaded) {
                iconLoaded=true;
                try {
                    string location=Assembly.GetExecutingAssembly().Location;
                    if(!String.IsNullOrEmpty(location)) {
                        using(var icon=System.Drawing.Icon.ExtractAssociatedIcon(location)) {
                            if(icon!=null) {
                                var src=Imaging.CreateBitmapSourceFromHIcon(icon.Handle,
                                    Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
                                if(src.CanFreeze) src.Freeze();
                                cachedIcon=src;
                            }
                        }
                    }
                } catch(Exception) {}
            }
        }
        if(cachedIcon!=null) window.Icon=cachedIcon;
    }

    static string DeriveAccentText(bool dark,string accentHex) {
        if(String.Equals(accentHex,"#1D4ED8",StringComparison.OrdinalIgnoreCase) ||
           String.Equals(accentHex,"#2563EB",StringComparison.OrdinalIgnoreCase))
            return dark?"#60A5FA":"#1D4ED8";
        if(String.Equals(accentHex,"#B45309",StringComparison.OrdinalIgnoreCase) ||
           String.Equals(accentHex,"#C26A1B",StringComparison.OrdinalIgnoreCase))
            return dark?"#F59E0B":"#B45309";
        return dark?"#34D399":"#1B5E44";
    }

    internal static void PopulateModePalette(ResourceDictionary resources,bool dark,string accent) {
        string accentText=DeriveAccentText(dark,accent);
        var fill=Ink(accent);var text=Ink(accentText);
        resources["AccentBg"]=resources["SwitchTrackOn"]=fill;
        resources["AccentText"]=resources["BorderFocus"]=text;
        resources["CheckActiveBg"]=dark?text:fill;
    }

    public static void PopulatePalette(ResourceDictionary resources,bool dark,string accentHex) {
        PopulatePalette(resources,dark,accentHex,ActiveAppearance);
    }

    public static void PopulatePalette(ResourceDictionary resources,bool dark,string accentHex,AppearanceSettings appearance) {
        var settings=appearance??new AppearanceSettings();
        bool warmDark=dark && settings.EffectiveDarkPreset()=="warm";
        bool alabaster=!dark && settings.EffectiveLightPreset()=="alabaster";
        PopulateModePalette(resources,dark,String.IsNullOrEmpty(accentHex)?(dark?"#1E7A56":"#1B5E44"):accentHex);
        var palette=new Dictionary<string,string> {
            {"AppBg",dark?(warmDark?"#141210":"#0F1419"):(alabaster?"#F6F3EC":"#F5F6F4")},
            {"SurfaceBg",dark?(warmDark?"#1C1916":"#161B22"):(alabaster?"#FFFDF9":"#FFFFFF")},
            {"SurfaceSubtleBg",dark?(warmDark?"#231F1B":"#1C222B"):(alabaster?"#F9F6F0":"#F8F9F7")},
            {"SurfaceHoverBg",dark?(warmDark?"#2B2621":"#252C36"):(alabaster?"#F1ECE2":"#F3F5F2")},
            {"SurfacePressedBg",dark?(warmDark?"#342E28":"#2E3642"):(alabaster?"#E8E1D4":"#E8ECE7")},
            {"TrackBg",dark?(warmDark?"#231F1B":"#1C222B"):(alabaster?"#EFEAE0":"#F3F5F2")},
            {"BorderSubtle",dark?(warmDark?"#312B25":"#262E38"):(alabaster?"#E5DFD3":"#E2E6E1")},
            {"BorderDefault",dark?(warmDark?"#433B33":"#36404D"):(alabaster?"#D3CBB9":"#CFD6D0")},
            {"BorderHover",dark?(warmDark?"#6E6358":"#5B6978"):(alabaster?"#A89E8B":"#96A59A")},
            {"TextPrimary",dark?(warmDark?"#EFEAE4":"#E8EEF4"):(alabaster?"#24201B":"#1D2420")},
            {"TextSecondary",dark?(warmDark?"#B9B0A6":"#B0B6BD"):(alabaster?"#595147":"#46544B")},
            {"TextMuted",dark?(warmDark?"#968C81":"#959EA7"):(alabaster?"#7B7266":"#6C7A71")},
            {"InputBg",dark?(warmDark?"#171412":"#12171D"):(alabaster?"#FFFDF9":"#FFFFFF")},
            {"InputReadOnlyBg",dark?(warmDark?"#201C19":"#1A2028"):(alabaster?"#F2EDE4":"#EFF2EE")},
            {"InputReadOnlyFg",dark?(warmDark?"#9B9085":"#8B9AA9"):(alabaster?"#6A6054":"#57635B")},
            {"SelectionTint",dark?(warmDark?"#2D4236":"#1F4B3B"):(alabaster?"#D6E2D7":"#CBE3D6")},
            {"ItemHoverBg",dark?(warmDark?"#2B2621":"#252C36"):(alabaster?"#F2EDE3":"#F2F5F2")},
            {"ItemSelectedBg",dark?(warmDark?"#22352C":"#1A352C"):(alabaster?"#E7EFE8":"#E6F1EB")},
            {"ItemSelectedBorder",dark?(warmDark?"#386852":"#2B6B54"):(alabaster?"#B5CDBB":"#B4D4C3")},
            {"CheckBg",dark?(warmDark?"#171412":"#12171D"):(alabaster?"#FFFDF9":"#FFFFFF")},
            {"CheckBorder",dark?(warmDark?"#5E544A":"#4D5E70"):(alabaster?"#A79D8B":"#9CA9A0")},
            {"CheckMarkStroke",dark?"#0D1419":"#FFFFFF"},
            {"ChipBg",dark?(warmDark?"#26221D":"#202730"):(alabaster?"#F4EFE6":"#F3F5F2")},
            {"ChipBorder",dark?(warmDark?"#3A332C":"#333D4A"):(alabaster?"#DDD5C7":"#D7DED8")},
            {"GhostHoverBg",dark?(warmDark?"#2B2621":"#252C36"):(alabaster?"#EEE8DC":"#EAEFEA")},
            {"GhostPressedBg",dark?(warmDark?"#342E28":"#2E3642"):(alabaster?"#E3DBC9":"#DFE6E0")},
            {"RailBg",dark?(warmDark?"#0E0C0B":"#0B0E12"):(alabaster?"#1A1715":"#14181C")},
            {"RailBorder",dark?(warmDark?"#29241F":"#212730"):(alabaster?"#2C2723":"#232A32")},
            {"ArrowStroke",dark?(warmDark?"#A1968B":"#8FA0B0"):(alabaster?"#6E6458":"#59685E")},
            {"SwitchTrackOff",dark?(warmDark?"#423A32":"#334150"):(alabaster?"#D4CCC0":"#C8D1CA")},
            {"SwitchTrackDisabled",dark?(warmDark?"#2F2A24":"#252F3A"):(alabaster?"#C4BCB0":"#B8C0BA")},
            {"SwitchThumb",dark?"#F1F5F9":"#FFFFFF"},
            {"InlineCodeBg",dark?(warmDark?"#2A241E":"#202934"):(alabaster?"#EFE9DE":"#EDF1EE")},
            {"QuoteBg",dark?(warmDark?"#211C17":"#1A222B"):(alabaster?"#F7F3EA":"#F6F8F6")},
            {"TableHeaderBg",dark?(warmDark?"#27221D":"#222933"):(alabaster?"#F2EDE2":"#F1F4F1")},
            {"DiffAddBg",dark?"#142B20":"#EAF6EE"},
            {"DiffDelBg",dark?"#31191C":"#FDEEEB"},
            {"DiffHunkBg",dark?"#182436":"#EEF3FA"},
            {"ScrollThumb",dark?"#4D7E8B98":"#4D7E8B98"},
            {"ScrollThumbHover",dark?"#887E8B98":"#887E8B98"},
            {"ScrollThumbDrag",dark?"#B37E8B98":"#B37E8B98"}
        };
        foreach(var kv in palette) resources[kv.Key]=Ink(kv.Value);
    }

    public static void ApplyWindowTheme(Window window,bool dark,string accentHex=null) {
        if(window==null) return;
        if(dialogTheme==null)using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Theme.xaml")) {
            if(stream!=null) {
                var root=(Grid)XamlReader.Load(stream);
                dialogTheme=root.Resources;
            }
        }
        if(dialogTheme!=null&&!window.Resources.MergedDictionaries.Contains(dialogTheme))window.Resources.MergedDictionaries.Add(dialogTheme);
        PopulatePalette(window.Resources,dark,accentHex);
        window.Background=(Brush)window.Resources["AppBg"];
        window.Foreground=(Brush)window.Resources["TextPrimary"];
        window.FontFamily=BodyFont;
        window.FontSize=14;
        TextOptions.SetTextFormattingMode(window,TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(window,TextRenderingMode.ClearType);
        window.SnapsToDevicePixels=true;
        window.UseLayoutRounding=true;
        ApplyAppIcon(window);
        if(window.IsLoaded) ApplyNativeTitleBar(window,dark);
        else window.SourceInitialized+=(s,e)=>ApplyNativeTitleBar(window,dark);
    }
}
}
