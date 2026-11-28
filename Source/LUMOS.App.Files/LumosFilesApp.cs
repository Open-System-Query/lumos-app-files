using System.Text;
using LUMOS.Sdk;
using LUMOS.UI;
using LUMOS.Core;

namespace LUMOS.App.Files;

public sealed class LumosFilesApp : ILumosApp
{
    private readonly ILumosAppContext _ctx;
    private LumuiConfirmDialog? _confirm;
    private String _filesDir = "/data/lumos";
    private readonly List<(String Name, Boolean IsDir, Int64 SizeBytes)> _fileEntries = [];
    private readonly List<(Int32 Index, Int32 X, Int32 Y, Int32 W, Int32 H)> _rowRects = [];
    private readonly Dictionary<String, RgbaImage?> _thumbCache = new(StringComparer.Ordinal);
    private Int32 _thumbCacheSizePx;
    private Int32 _selectedIdx = -1;
    private Int32 _filesScrollPx;
    private Int32 _filesContentH;
    private Int32 _filesViewH;

    // Text preview state
    private String? _textPreviewPath;
    private String? _textPreviewTitle;
    private Int64 _textPreviewSize;
    private String[] _textPreviewLines = [];

    // Inline image preview state
    private String? _imagePreviewPath;
    private String? _imagePreviewTitle;
    private Int64 _imagePreviewSize;
    private RgbaImage? _imagePreviewBmp;
    private Int32 _imagePreviewW;
    private Int32 _imagePreviewH;

    private Boolean _fileInfoOpen;

    private static readonly HashSet<String> InternalLumosConfigFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "theme", "accent", "brightness", "volume", "lang", "nav_mode", "cap_glow",
        "saver", "saver_threshold", "saver_auto_suppressed", "auto_rotate", "orientation", "pin_enabled", "pin_code", "pin.hash", "pin_attempts.cfg", "lock_timeout", "text_size", "reduced_motion", "hero_image",
        "chime_idx", "sleep_timeout", "clock.cfg", "alarms.cfg", "quick_actions.cfg",
        "bookmarks.cfg", "timeline.cfg", "timeline_events.cfg", "welcome_dismissed",
        "permissions.cfg", "wpa.conf", "fm_presets.txt", "fm_favorites.cfg",
        "start_tiles.cfg", "today_feed.json", "today_hero.png", "calendar_events.cfg",
        "uninstalled_apps.cfg"
    };

    public LumosFilesApp(ILumosAppContext ctx)
    {
        _ctx = ctx;
        if (!Directory.Exists(_filesDir))
        {
            _filesDir = Directory.Exists("/data") ? "/data" : "/";
        }

        LoadFilesDir(_filesDir);
    }

    public String AppId => AppModule.Manifest.Id;
    public LumosAppManifest Manifest => AppModule.Manifest;

    public Boolean OnHardwareBack()
    {
        if (_confirm is not null) { _confirm = null; return true; }
        if (_imagePreviewTitle is not null)
        {
            if (_fileInfoOpen) { _fileInfoOpen = false; return true; }
            CloseImagePreview();
            return true;
        }

        if (_textPreviewTitle is not null)
        {
            if (_fileInfoOpen) { _fileInfoOpen = false; return true; }
            CloseTextPreview();
            return true;
        }

        return false;
    }

    public void OnVerticalScroll(Int32 deltaY)
    {
        if (_confirm is not null || _textPreviewTitle is not null || _imagePreviewTitle is not null) return;
        FramebufferCanvas fb = _ctx.Display.Canvas;
        Int32 viewH = _filesViewH > 0 ? _filesViewH : Math.Max(fb.Sc(140), fb.Height - _ctx.Display.NavBarHeight - LumuiChrome.StatusBarHeight(fb) - fb.Sc(8));
        Int32 maxScroll = Math.Max(0, _filesContentH - viewH);
        _filesScrollPx = Math.Clamp(_filesScrollPx - deltaY, 0, maxScroll);
    }

    public IReadOnlyList<LumosContextMenuItem>? GetContextMenuAt(Int32 x, Int32 y)
    {
        if (_imagePreviewPath is not null)
        {
            List<LumosContextMenuItem> imgMenu =
            [
                new("copy_image", "Copy image", LumuiDesignTokens.Glyphs.Image),
                new("copy_file", "Copy file", LumuiDesignTokens.Glyphs.Folder)
            ];
            if (_imagePreviewPath.StartsWith("/data/lumos/", StringComparison.Ordinal))
            {
                imgMenu.Add(new("delete_item", "Delete", LumuiDesignTokens.Glyphs.Trash, IsDanger: true));
            }

            return imgMenu;
        }

        if (_textPreviewPath is not null)
        {
            return
            [
                new("copy_text", "Copy text", LumuiDesignTokens.Glyphs.FileLines),
                new("copy_file", "Copy file", LumuiDesignTokens.Glyphs.Folder)
            ];
        }

        Int32 idx = FindRowIndexAt(x, y);
        LumosClipboardData clip = LumosClipboardStore.Current;
        Boolean canPaste = CanWriteCurrentDir() && (clip.Kind == LumosClipboardKind.FilePath || clip.Kind == LumosClipboardKind.ImagePng);

        if (idx >= 0 && idx < _fileEntries.Count)
        {
            _selectedIdx = idx;
            (String name, Boolean isDir, Int64 _) = _fileEntries[idx];
            String full = Path.Combine(_filesDir, name);
            Boolean isImg = !isDir && LumosWebImageDecoder.IsSupportedImageExtension(Path.GetExtension(name));
            List<LumosContextMenuItem> menu = [new("open_item", "Open", LumuiDesignTokens.Glyphs.Expand)];
            if (isImg)
            {
                menu.Add(new("copy_image", "Copy image", LumuiDesignTokens.Glyphs.Image));
            }

            menu.Add(new("copy_file", "Copy", LumuiDesignTokens.Glyphs.FileLines));
            if (CanDeletePath(full))
            {
                menu.Add(new("cut_file", "Cut", LumuiDesignTokens.Glyphs.ArrowsLeftRight));
            }

            if (canPaste)
            {
                menu.Add(new("paste_here", "Paste", LumuiDesignTokens.Glyphs.Plus));
            }

            if (CanDeletePath(full))
            {
                menu.Add(new("delete_item", "Delete", LumuiDesignTokens.Glyphs.Trash, IsDanger: true));
            }

            return menu;
        }

        if (canPaste)
        {
            return [new LumosContextMenuItem("paste_here", clip.Kind == LumosClipboardKind.ImagePng ? "Paste image" : "Paste", LumuiDesignTokens.Glyphs.Plus)];
        }

        return null;
    }

    public Boolean HandleContextMenuAction(String actionId, Int32 x, Int32 y)
    {
        if (actionId == "paste_here")
        {
            return TryPasteClipboard();
        }

        if (_imagePreviewPath is not null)
        {
            if (actionId == "copy_image") return CopyImageFile(_imagePreviewPath);
            if (actionId == "copy_file") { LumosClipboardStore.SetFile(_imagePreviewPath, isCut: false); return true; }
            if (actionId == "delete_item")
            {
                _confirm = new LumuiConfirmDialog("Delete file?", _imagePreviewTitle ?? "Remove this file permanently?", "Delete", LumuiDesignTokens.Glyphs.Trash, IsDanger: true, LiteAction.FileDeleteConfirm, ConfirmStrParam: _imagePreviewPath);
                return true;
            }

            return false;
        }

        if (_textPreviewPath is not null)
        {
            if (actionId == "copy_text") { LumosClipboardStore.SetText(String.Join("\n", _textPreviewLines)); return true; }
            if (actionId == "copy_file") { LumosClipboardStore.SetFile(_textPreviewPath, isCut: false); return true; }
            return false;
        }

        Int32 idx = FindRowIndexAt(x, y);
        if (idx < 0) idx = _selectedIdx;
        if (idx < 0 || idx >= _fileEntries.Count) return false;

        (String name, Boolean isDir, Int64 sz) = _fileEntries[idx];
        String full = Path.Combine(_filesDir, name);

        switch (actionId)
        {
            case "open_item":
                OpenEntry(idx);
                return true;
            case "copy_image":
                return !isDir && CopyImageFile(full);
            case "copy_file":
                LumosClipboardStore.SetFile(full, isCut: false);
                return true;
            case "cut_file":
                LumosClipboardStore.SetFile(full, isCut: true);
                return true;
            case "delete_item":
                if (CanDeletePath(full))
                {
                    _confirm = new LumuiConfirmDialog(isDir ? "Delete folder?" : "Delete file?", name, "Delete", LumuiDesignTokens.Glyphs.Trash, IsDanger: true, LiteAction.FileDeleteConfirm, ConfirmStrParam: full);
                    return true;
                }

                return false;
            default:
                _ = sz;
                return false;
        }
    }

    public Boolean TryCopySelection()
    {
        if (_imagePreviewPath is not null)
        {
            return CopyImageFile(_imagePreviewPath);
        }

        if (_textPreviewPath is not null)
        {
            LumosClipboardStore.SetText(String.Join("\n", _textPreviewLines));
            return true;
        }

        if (_selectedIdx >= 0 && _selectedIdx < _fileEntries.Count)
        {
            String full = Path.Combine(_filesDir, _fileEntries[_selectedIdx].Name);
            LumosClipboardStore.SetFile(full, isCut: false);
            return true;
        }

        return false;
    }

    public Boolean TryCutSelection()
    {
        if (_imagePreviewPath is null && _textPreviewPath is null && _selectedIdx >= 0 && _selectedIdx < _fileEntries.Count)
        {
            String full = Path.Combine(_filesDir, _fileEntries[_selectedIdx].Name);
            if (CanDeletePath(full))
            {
                LumosClipboardStore.SetFile(full, isCut: true);
                return true;
            }
        }

        return false;
    }

    public Boolean TryPasteClipboard()
    {
        if (!CanWriteCurrentDir()) return false;
        LumosClipboardData clip = LumosClipboardStore.Current;

        if (clip.Kind == LumosClipboardKind.ImagePng && clip.ImagePngBytes is { Length: > 8 })
        {
            try
            {
                String baseName = $"Pasted_{DateTime.Now:yyyyMMdd_HHmmss}.png";
                String dst = ResolveUniquePath(_filesDir, baseName);
                File.WriteAllBytes(dst, clip.ImagePngBytes);
                LoadFilesDir(_filesDir);
                _ctx.Display.ShowToast("files", "Files", $"Saved {Path.GetFileName(dst)}");
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (clip.Kind == LumosClipboardKind.FilePath && !String.IsNullOrWhiteSpace(clip.FilePath))
        {
            String src = clip.FilePath;
            Boolean isFile = File.Exists(src);
            Boolean isDir = !isFile && Directory.Exists(src);
            if (!isFile && !isDir) return false;

            try
            {
                String name = Path.GetFileName(src.TrimEnd('/'));
                String dst = ResolveUniquePath(_filesDir, name);
                if (isDir)
                {
                    if (dst.StartsWith(src.TrimEnd('/') + "/", StringComparison.Ordinal)) return false;
                    CopyDirectoryRecursive(src, dst);
                    if (clip.IsCut && CanDeletePath(src))
                    {
                        Directory.Delete(src, recursive: true);
                        LumosClipboardStore.SetFile(dst, isCut: false);
                    }
                }
                else
                {
                    if (clip.IsCut && CanDeletePath(src))
                    {
                        File.Move(src, dst);
                        LumosClipboardStore.SetFile(dst, isCut: false);
                    }
                    else
                    {
                        File.Copy(src, dst, overwrite: false);
                    }
                }

                LoadFilesDir(_filesDir);
                _ctx.Display.ShowToast("files", "Files", clip.IsCut ? $"Moved {Path.GetFileName(dst)}" : $"Copied {Path.GetFileName(dst)}");
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private Boolean CopyImageFile(String path)
    {
        Byte[]? png = LumosWebImageDecoder.LoadImageAsPngBytes(path);
        if (png is null || png.Length < 8) return false;
        LumosClipboardStore.SetImagePng(png, path);
        return true;
    }

    private Boolean CanWriteCurrentDir() =>
        _filesDir.StartsWith("/data", StringComparison.Ordinal) ||
        _filesDir.StartsWith("/tmp", StringComparison.Ordinal);

    private static Boolean CanDeletePath(String fullPath) =>
        fullPath.StartsWith("/data/lumos/", StringComparison.Ordinal) ||
        fullPath.StartsWith("/tmp/", StringComparison.Ordinal);

    private static String ResolveUniquePath(String dir, String fileName)
    {
        String candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        String stem = Path.GetFileNameWithoutExtension(fileName);
        String ext = Path.GetExtension(fileName);
        for (Int32 n = 2; n < 500; n++)
        {
            String next = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(next) && !Directory.Exists(next)) return next;
        }

        return Path.Combine(dir, $"{stem}_{Environment.TickCount64}{ext}");
    }

    private static void CopyDirectoryRecursive(String srcDir, String dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (String file in Directory.GetFiles(srcDir))
        {
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: false);
        }

        foreach (String sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
        }
    }

    private Int32 FindRowIndexAt(Int32 x, Int32 y)
    {
        for (Int32 i = _rowRects.Count - 1; i >= 0; i--)
        {
            (Int32 idx, Int32 rx, Int32 ry, Int32 rw, Int32 rh) = _rowRects[i];
            if (x >= rx && x <= rx + rw && y >= ry && y <= ry + rh) return idx;
        }

        return -1;
    }

    public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH)
    {
        fb.FillRect(0, 0, fb.Width, fb.Height, th.Bg);
        _rowRects.Clear();
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        if (!_ctx.System.Permissions.IsGranted(AppId, LumosPermission.StorageFiles))
        {
            Int32 py = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "STORAGE", "Files");
            DrawPermissionBlocked(fb, hits, th, pad, py, fw, "File access permission is disabled.");
            return;
        }

        if (_imagePreviewTitle is not null && _imagePreviewPath is not null)
        {
            RenderImagePreview(fb, hits, th, barH, navH, pad, fw);
            return;
        }

        if (_textPreviewTitle is not null)
        {
            Int32 vy = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "DOCUMENT", _textPreviewTitle, LiteAction.FileCloseViewer, LumuiDesignTokens.Glyphs.ArrowLeft);
            Int32 appBarH = LumuiChrome.AppBarHeight(fb);
            Int32 h = fb.Height - navH - appBarH - vy - fb.Sc(10);
            fb.FillRect(pad, vy, fw, h, th.Surface);
            Int32 ly = vy + fb.Sc(22);
            for (Int32 i = 0; i < _textPreviewLines.Length && ly < vy + h - fb.Sc(12); i++)
            {
                fb.DrawText(pad + fb.Sc(12), ly, _textPreviewLines[i], fb.Sc(12.5f), 0, th.Ink, fw - fb.Sc(24));
                ly += fb.Sc(19);
            }

            if (_fileInfoOpen)
            {
                Int32 ih = fb.Sc(92);
                Int32 iy = fb.Height - navH - appBarH - ih;
                fb.FillRect(0, iy, fb.Width, ih, th.Surface2);
                fb.FillRect(0, iy, fb.Width, fb.Sc(2), th.Accent);
                fb.DrawText(pad, iy + fb.Sc(22), "FILE INFO", fb.Sc(10), 1, th.InkAccent, fw);
                fb.DrawText(pad, iy + fb.Sc(46), _textPreviewPath ?? _textPreviewTitle, fb.Sc(12), 1, th.Ink, fw);
                fb.DrawText(pad, iy + fb.Sc(70), $"{FormatBytes(_textPreviewSize)}  •  {_textPreviewLines.Length} lines", fb.Sc(11.5f), 0, th.Ink2, fw);
            }

            Boolean canDel = _textPreviewPath is not null && CanDeletePath(_textPreviewPath);
            ReadOnlySpan<LumuiAppBarItem> bar =
            [
                new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Info, "Info", LiteAction.FileToggleInfo),
                new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Trash, "Delete", LiteAction.FileDeleteRequest, IsDanger: true, IsDisabled: !canDel)
            ];
            LumuiChrome.DrawBottomAppBar(fb, hits, th, navH, bar);
            if (_confirm is not null) LumuiChrome.DrawConfirmSheet(fb, hits, th, navH, _confirm);
            return;
        }

        Int32 clipTop = barH;
        Int32 listBot = fb.Height - navH - fb.Sc(8);
        Int32 viewH = Math.Max(1, listBot - clipTop);

        fb.SetClip(0, clipTop, fb.Width, listBot);
        Int32 startY = clipTop - _filesScrollPx;
        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, startY, "STORAGE", "Files", clipTopMinY: clipTop);

        (String Label, String Path, Int32 Glyph)[] cats =
        [
            ("Home", "/data/lumos", LumuiDesignTokens.Glyphs.House),
            ("Music", "/opt/lumos/media", LumuiDesignTokens.Glyphs.Music),
            ("Photos", "/opt/lumos/images", LumuiDesignTokens.Glyphs.Image),
            ("Device", "/", LumuiDesignTokens.Glyphs.HardDrive)
        ];
        Int32 gap = fb.Sc(6);
        Int32 cw = (fw - (gap * 3)) / 4;
        Int32 catHitStart = hits.Count;
        for (Int32 i = 0; i < cats.Length; i++)
        {
            Boolean active = _filesDir.Equals(cats[i].Path, StringComparison.Ordinal);
            LumuiChrome.DrawIconLabelButton(
                fb, hits, pad + (i * (cw + gap)), y, cw, fb.Sc(38),
                active ? th.Accent : th.Surface, active ? 0U : th.Hairline, active ? FramebufferCanvas.Hex(0xFFFFFF) : th.Ink,
                cats[i].Glyph, 3, cats[i].Label, LiteAction.FileCategory, i, cats[i].Path);
        }

        LumuiChrome.ClampRecentHits(hits, catHitStart, clipTop, listBot);
        y += fb.Sc(46);

        Int32 upW = fb.Sc(44);
        Int32 crumbHitStart = hits.Count;
        fb.FillRect(pad, y, fw - upW - fb.Sc(6), fb.Sc(34), th.Surface);
        fb.DrawText(pad + fb.Sc(12), y + fb.Sc(22), FormatBreadcrumb(_filesDir), fb.Sc(12), 1, th.Ink2, fw - upW - fb.Sc(24));
        LiteUiPrimitives.DrawIconButton(fb, hits, pad + fw - upW, y, upW, fb.Sc(34), th.Surface2, th.Hairline, _filesDir == "/" ? th.Hairline : th.Ink, LumuiDesignTokens.Glyphs.ArrowUp, fb.Sc(13), 3, _filesDir == "/" ? LiteAction.None : LiteAction.FileUp);
        LumuiChrome.ClampRecentHits(hits, crumbHitStart, clipTop, listBot);
        y += fb.Sc(44);

        if (_fileEntries.Count == 0)
        {
            _filesContentH = 0;
            _filesViewH = viewH;
            _filesScrollPx = 0;
            fb.ResetClip();
            LumuiChrome.DrawEmptyState(fb, hits, th, Math.Max(clipTop, y), listBot, LumuiDesignTokens.Glyphs.Folder, "Folder is empty");
            return;
        }

        Int32 thumbSz = fb.Sc(38);
        if (_thumbCacheSizePx != thumbSz)
        {
            _thumbCache.Clear();
            _thumbCacheSizePx = thumbSz;
        }

        Int32 cy = y;
        Int32 rh = fb.Sc(52);
        for (Int32 i = 0; i < _fileEntries.Count; i++)
        {
            if (cy + rh >= clipTop && cy <= listBot)
            {
                (String name, Boolean isDir, Int64 size) = _fileEntries[i];
                Boolean isSelected = i == _selectedIdx;
                fb.FillRect(pad, cy, fw, rh, isSelected ? th.Surface2 : th.Surface);
                if (isSelected)
                {
                    fb.FillRect(pad, cy, fb.Sc(3), rh, th.Accent);
                }

                Int32 textOffsetX = fb.Sc(52);
                String ext = Path.GetExtension(name);
                if (!isDir && LumosWebImageDecoder.IsSupportedImageExtension(ext))
                {
                    String fullPath = Path.Combine(_filesDir, name);
                    if (!_thumbCache.TryGetValue(fullPath, out RgbaImage? thumb))
                    {
                        if (_thumbCache.Count > 64) _thumbCache.Clear();
                        thumb = LumosWebImageDecoder.LoadImageFileScaled(fullPath, thumbSz, thumbSz, uniformFill: true, th.Surface2);
                        _thumbCache[fullPath] = thumb;
                    }

                    Int32 tx = pad + fb.Sc(8);
                    Int32 ty = cy + ((rh - thumbSz) / 2);
                    if (thumb is not null)
                    {
                        fb.BlitOpaqueClipped(thumb, tx, ty, thumbSz, thumbSz);
                        fb.StrokeRect(tx, ty, thumbSz, thumbSz, 1, th.Hairline);
                    }
                    else
                    {
                        fb.DrawGlyphCentered(pad + fb.Sc(24), cy + (rh / 2), LumuiDesignTokens.Glyphs.Image, fb.Sc(15), 3, th.Ink2);
                    }
                }
                else
                {
                    fb.DrawGlyphCentered(pad + fb.Sc(24), cy + (rh / 2), isDir ? LumuiDesignTokens.Glyphs.Folder : IconForFileExt(name), fb.Sc(15), 3, isDir ? th.Accent : th.Ink2);
                }

                fb.DrawText(pad + textOffsetX, cy + fb.Sc(31), name, fb.Sc(14), isDir ? 1 : 0, th.Ink, fw - textOffsetX - fb.Sc(74));
                if (!isDir)
                {
                    String sz = FormatBytes(size);
                    Int32 sw = fb.MeasureText(sz, fb.Sc(11), 0);
                    fb.DrawText(pad + fw - sw - fb.Sc(12), cy + fb.Sc(31), sz, fb.Sc(11), 0, th.Ink2, sw + 6);
                }
                else
                {
                    fb.DrawGlyphCentered(pad + fw - fb.Sc(14), cy + (rh / 2), LumuiDesignTokens.Glyphs.ChevronRight, fb.Sc(11), 3, th.Ink2);
                }

                Int32 ht = Math.Max(clipTop, cy);
                Int32 hb = Math.Min(listBot, cy + rh);
                if (hb > ht)
                {
                    LiteUiPrimitives.AddHit(fb, hits, pad, ht, fw, hb - ht, LiteAction.FileOpen, i);
                    _rowRects.Add((i, pad, ht, fw, hb - ht));
                }
            }

            cy += rh + fb.Sc(5);
        }

        _filesContentH = Math.Max(0, (cy - startY) + fb.Sc(10));
        _filesViewH = viewH;
        LumuiChrome.DrawScrollbar(fb, th, clipTop, listBot, _filesContentH, _filesScrollPx);
        fb.ResetClip();
        if (_confirm is not null) LumuiChrome.DrawConfirmSheet(fb, hits, th, navH, _confirm);
    }

    private void RenderImagePreview(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH, Int32 pad, Int32 fw)
    {
        Int32 vy = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "IMAGE", _imagePreviewTitle!, LiteAction.FileCloseViewer, LumuiDesignTokens.Glyphs.ArrowLeft);
        Int32 appBarH = LumuiChrome.AppBarHeight(fb);
        Int32 availH = Math.Max(120, fb.Height - navH - appBarH - vy - fb.Sc(10));
        fb.FillRect(pad, vy, fw, availH, FramebufferCanvas.Hex(0x0B0E14));

        if (_imagePreviewBmp is null || _imagePreviewW != fw || _imagePreviewH != availH)
        {
            _imagePreviewW = fw;
            _imagePreviewH = availH;
            _imagePreviewBmp = LumosWebImageDecoder.LoadImageFileScaled(_imagePreviewPath!, fw, availH, uniformFill: false, 0xFF0B0E14U);
        }

        if (_imagePreviewBmp is not null)
        {
            Int32 ix = pad + ((fw - _imagePreviewBmp.Width) / 2);
            Int32 iy = vy + ((availH - _imagePreviewBmp.Height) / 2);
            fb.BlitOpaqueClipped(_imagePreviewBmp, ix, iy, _imagePreviewBmp.Width, _imagePreviewBmp.Height);
        }

        if (_fileInfoOpen)
        {
            Int32 ih = fb.Sc(92);
            Int32 iy = fb.Height - navH - appBarH - ih;
            fb.FillRect(0, iy, fb.Width, ih, th.Surface2);
            fb.FillRect(0, iy, fb.Width, fb.Sc(2), th.Accent);
            fb.DrawText(pad, iy + fb.Sc(22), "FILE INFO", fb.Sc(10), 1, th.InkAccent, fw);
            fb.DrawText(pad, iy + fb.Sc(46), _imagePreviewPath!, fb.Sc(12), 1, th.Ink, fw);
            fb.DrawText(pad, iy + fb.Sc(70), FormatBytes(_imagePreviewSize), fb.Sc(11.5f), 0, th.Ink2, fw);
        }

        Boolean canDel = CanDeletePath(_imagePreviewPath!);
        ReadOnlySpan<LumuiAppBarItem> bar =
        [
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Info, "Info", LiteAction.FileToggleInfo),
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Trash, "Delete", LiteAction.FileDeleteRequest, IsDanger: true, IsDisabled: !canDel)
        ];
        LumuiChrome.DrawBottomAppBar(fb, hits, th, navH, bar);
        if (_confirm is not null) LumuiChrome.DrawConfirmSheet(fb, hits, th, navH, _confirm);
    }

    public Boolean HandleAction(HitBox hit, Int32 tapX = 0, Int32 tapY = 0)
    {
        _ = tapX;
        _ = tapY;
        if (_confirm is not null)
        {
            if (hit.Action == LiteAction.ConfirmCancel) { _confirm = null; return true; }
            if (hit.Action == LiteAction.ConfirmAccept)
            {
                LumuiConfirmDialog d = _confirm;
                _confirm = null;
                if (d.ConfirmAction == LiteAction.FileDeleteConfirm && !String.IsNullOrEmpty(d.ConfirmStrParam))
                {
                    try
                    {
                        if (Directory.Exists(d.ConfirmStrParam)) Directory.Delete(d.ConfirmStrParam, recursive: true);
                        else if (File.Exists(d.ConfirmStrParam)) File.Delete(d.ConfirmStrParam);
                    }
                    catch { }

                    CloseTextPreview();
                    CloseImagePreview();
                    LoadFilesDir(_filesDir);
                }

                return true;
            }

            return true;
        }

        switch (hit.Action)
        {
            case LiteAction.PermJumpSettings:
                _ctx.System.RequestLaunchApp("settings:permissions");
                return true;
            case LiteAction.FileCategory:
                if (!String.IsNullOrEmpty(hit.StrParam) && Directory.Exists(hit.StrParam)) LoadFilesDir(hit.StrParam);
                return true;
            case LiteAction.FileOpen:
                OpenEntry(hit.Param);
                return true;
            case LiteAction.FileUp:
                LoadFilesDir(Directory.GetParent(_filesDir)?.FullName ?? "/");
                return true;
            case LiteAction.FileCloseViewer:
                CloseTextPreview();
                CloseImagePreview();
                return true;
            case LiteAction.FileToggleInfo:
                _fileInfoOpen = !_fileInfoOpen;
                return true;
            case LiteAction.FileDeleteRequest:
            {
                String? delPath = _imagePreviewPath ?? _textPreviewPath;
                String? delTitle = _imagePreviewTitle ?? _textPreviewTitle;
                if (delPath is not null)
                {
                    _confirm = new LumuiConfirmDialog("Delete file?", delTitle ?? "Remove this file permanently?", "Delete", LumuiDesignTokens.Glyphs.Trash, IsDanger: true, LiteAction.FileDeleteConfirm, ConfirmStrParam: delPath);
                }

                return true;
            }
            default:
                return false;
        }
    }

    private void OpenEntry(Int32 idx)
    {
        if (idx < 0 || idx >= _fileEntries.Count) return;
        _selectedIdx = idx;
        (String name, Boolean isDir, Int64 sz) = _fileEntries[idx];
        String full = Path.Combine(_filesDir, name);
        if (isDir)
        {
            LoadFilesDir(full);
            return;
        }

        String ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext == ".lumos")
        {
            LumosInstallResult res = LumosPackageInstaller.InstallPackage(full, sourceId: "files");
            _ctx.Display.ShowToast("files", "Files", res.Message);
            if (res.SideloadBlocked)
            {
                _ctx.System.RequestLaunchApp("settings:sideload");
            }
        }
        else if (ext is ".wav" or ".mp3" or ".ogg")
        {
            _ctx.System.RequestLaunchApp("music");
        }
        else if (LumosWebImageDecoder.IsSupportedImageExtension(ext))
        {
            _imagePreviewPath = full;
            _imagePreviewTitle = name;
            _imagePreviewSize = sz;
            _imagePreviewBmp = null;
            _fileInfoOpen = false;
        }
        else
        {
            try
            {
                _textPreviewPath = full;
                _textPreviewTitle = name;
                _textPreviewSize = sz;
                _textPreviewLines = File.ReadAllText(full, Encoding.UTF8).Split('\n');
                _fileInfoOpen = false;
            }
            catch { _textPreviewTitle = null; }
        }
    }

    private void CloseTextPreview()
    {
        _textPreviewTitle = null;
        _textPreviewPath = null;
        _textPreviewLines = [];
        _fileInfoOpen = false;
    }

    private void CloseImagePreview()
    {
        _imagePreviewTitle = null;
        _imagePreviewPath = null;
        _imagePreviewBmp = null;
        _fileInfoOpen = false;
    }

    private void LoadFilesDir(String dir)
    {
        _filesDir = dir;
        _filesScrollPx = 0;
        _selectedIdx = -1;
        _fileEntries.Clear();
        _thumbCache.Clear();
        Boolean isLumosRoot = dir.TrimEnd('/').Equals("/data/lumos", StringComparison.Ordinal);
        try
        {
            foreach (String d in Directory.GetDirectories(dir).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
            {
                String dn = Path.GetFileName(d);
                if (isLumosRoot && (dn.Equals("oem", StringComparison.OrdinalIgnoreCase) || dn.StartsWith('.'))) continue;
                _fileEntries.Add((dn, true, 0));
            }

            foreach (String f in Directory.GetFiles(dir).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
            {
                String fn = Path.GetFileName(f);
                if (isLumosRoot && (InternalLumosConfigFiles.Contains(fn) || fn.StartsWith('.'))) continue;
                Int64 sz = 0;
                try { sz = new FileInfo(f).Length; } catch { }
                _fileEntries.Add((fn, false, sz));
            }
        }
        catch { }
    }

    private static String FormatBreadcrumb(String path) => path switch
    {
        "/data/lumos" => "Home",
        "/opt/lumos/media" => "Music",
        "/opt/lumos/images" => "Photos",
        "/" => "Device",
        _ => path.Replace("/data/lumos", "Home", StringComparison.Ordinal)
    };

    private static Int32 IconForFileExt(String name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" => LumuiDesignTokens.Glyphs.Image,
        ".wav" or ".mp3" or ".ogg" => LumuiDesignTokens.Glyphs.Music,
        ".txt" or ".md" or ".cfg" or ".json" or ".log" => LumuiDesignTokens.Glyphs.FileLines,
        _ => LumuiDesignTokens.Glyphs.File
    };

    private static String FormatBytes(Int64 bytes)
    {
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    private static void DrawPermissionBlocked(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 y, Int32 fw, String message)
    {
        fb.FillRect(pad, y, fw, fb.Sc(136), th.Surface);
        fb.FillRect(pad, y, fb.Sc(4), fb.Sc(136), th.Danger);
        fb.DrawGlyphCentered(pad + fb.Sc(26), y + fb.Sc(30), LumuiDesignTokens.Glyphs.Shield, fb.Sc(18), 3, th.Danger);
        fb.DrawText(pad + fb.Sc(48), y + fb.Sc(36), "Permission required", fb.Sc(16), 1, th.Ink, fw - fb.Sc(60));
        fb.DrawText(pad + fb.Sc(16), y + fb.Sc(66), message, fb.Sc(12.5f), 0, th.Ink2, fw - fb.Sc(32));
        LumuiChrome.DrawIconLabelButton(fb, hits, pad + fb.Sc(16), y + fb.Sc(84), fb.Sc(164), fb.Sc(38), th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), LumuiDesignTokens.Glyphs.Gear, 3, "Permissions", LiteAction.PermJumpSettings);
    }

    public void Dispose() { }
}
