using LUMOS.Sdk;
using LUMOS.UI;
using LUMOS.Core;

namespace LUMOS.App.Files;

public static class AppModule
{
    public static readonly LumosAppManifest Manifest = new(
        Id: "files",
        DisplayName: "Files",
        Version: "1.0.0",
        Category: "Utilities",
        BrandHex: "#B5791E",
        IconGlyph: LumuiDesignTokens.Glyphs.Folder,
        RequiredPermissions: [LumosPermission.StorageFiles, LumosPermission.StorageMedia]);

    public static void Register() =>
        LumosAppRegistry.Register(Manifest, static (ctx, _) => new LumosFilesApp(ctx));
}
