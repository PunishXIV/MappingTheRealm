using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using MappingTheRealm.Navigation.TravelUI;
using System;
using System.IO;

namespace MappingTheRealm.Navigation;

internal static class UiFonts
{
    private const string TextFile = "IBMPlexSansCondensed-Regular.ttf";
    private static readonly Handle text = new(TextFile, 1f);

    internal static IDisposable? PushText() => text.Push();

    internal static void Dispose() => text.Dispose();

    private sealed class Handle(string file, float scale) : IDisposable
    {
        private IFontHandle? font;
        private bool missing;

        internal IDisposable? Push()
        {
            if (WorldTravelTheme.Kind == UiThemeKind.Dalamud || missing) return null;
            if (font == null)
            {
                var path = Path.Combine(Svc.PluginInterface.AssemblyLocation.Directory!.FullName, "Fonts", file);
                if (!File.Exists(path))
                {
                    missing = true;
                    return null;
                }
                font = Svc.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(toolkit =>
                {
                    var size = UiBuilder.DefaultFontSizePx * scale;
                    var added = toolkit.AddFontFromFile(path, new SafeFontConfig { SizePx = size });
                    toolkit.AttachExtraGlyphsForDalamudLanguage(new SafeFontConfig { SizePx = size, MergeFont = added });
                }));
            }
            return font.Available ? font.Push() : null;
        }

        public void Dispose() => font?.Dispose();
    }
}
