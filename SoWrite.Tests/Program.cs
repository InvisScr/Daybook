using Avalonia;
using System.Text.Json;
using SoWrite.Models;
using SoWrite.Security;
using SoWrite.Services;
using SoWrite.Text;

var failures = 0;
void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail is null ? "" : "  — " + detail)}");
    if (!ok) failures++;
}

// Fast KDF so the test suite does not take a minute.
var fast = new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 };

// ---- 1. Raw crypto round trip ----
{
    var key = SecretKey.Create("correct horse", fast);
    var box = VaultCrypto.Encrypt(key, "attack at dawn", "hint text");
    Check("encrypt/decrypt round trip", VaultCrypto.Decrypt(key, box) == "attack at dawn");
    Check("hint preserved", box.Hint == "hint text");

    Check("right password opens", VaultCrypto.TryOpen(box, "correct horse", out _, out var pt) && pt == "attack at dawn");
    Check("wrong password rejected", !VaultCrypto.TryOpen(box, "wrong horse", out _, out _));

    // Tamper with one ciphertext byte: GCM must reject it.
    var raw = Convert.FromBase64String(box.Data);
    raw[0] ^= 0xFF;
    var tampered = new ProtectedBox { Kdf = box.Kdf, Salt = box.Salt, Nonce = box.Nonce, Data = Convert.ToBase64String(raw) };
    Check("tampering detected", !VaultCrypto.TryOpen(tampered, "correct horse", out _, out _));

    // Nonce must differ per encryption, or AES-GCM breaks catastrophically.
    var a = VaultCrypto.Encrypt(key, "same text");
    var b = VaultCrypto.Encrypt(key, "same text");
    Check("fresh nonce per encryption", a.Nonce != b.Nonce && a.Data != b.Data);
}

// ---- 2. Password generator ----
{
    var recipe = new PasswordRecipe { Length = 24, Symbols = true, AvoidAmbiguous = true };
    var pw = PasswordGenerator.Generate(recipe);
    Check("generated length", pw.Length == 24, pw);
    Check("no ambiguous chars", !pw.Any(c => "0O1lI|`'\";:,.".Contains(c)), pw);
    Check("has all classes",
        pw.Any(char.IsLower) && pw.Any(char.IsUpper) && pw.Any(char.IsDigit) && pw.Any(c => !char.IsLetterOrDigit(c)), pw);

    var many = Enumerable.Range(0, 50).Select(_ => PasswordGenerator.Generate(recipe)).ToHashSet();
    Check("generator not deterministic", many.Count == 50);

    // A digits-only recipe must not silently emit letters.
    var digitsOnly = PasswordGenerator.Generate(new PasswordRecipe
        { Length = 12, Lowercase = false, Uppercase = false, Digits = true, Symbols = false });
    Check("respects disabled classes", digitsOnly.All(char.IsDigit), digitsOnly);
}

// ---- 3. Vault store: unprotected folder ----
var root = Path.Combine(Path.GetTempPath(), "sowrite-test-" + Guid.NewGuid().ToString("n"));
var store = new VaultStore(root);
{
    var path = store.CreateFolder("My Notes");
    Check("folder file created", File.Exists(path));

    var list = store.ListFolders();
    Check("folder listed by title", list.Count == 1 && list[0].Title == "My Notes" && !list[0].IsProtected);

    var file = store.ReadFile(path);
    var payload = store.OpenUnprotected(file);
    Check("default tab created", payload.Tabs.Count == 1 && payload.Tabs[0].Title == "Main");

    // Add a document and save.
    payload.Tabs[0].Documents!.Add(new DocumentData { Title = "Shopping", Content = "milk\neggs" });
    store.ApplyPayload(file, payload, null);
    store.Save(path, file);

    var reread = store.OpenUnprotected(store.ReadFile(path));
    Check("document persisted",
        reread.Tabs[0].Documents![0].Content == "milk\neggs",
        reread.Tabs[0].Documents![0].Content);
}

// ---- 4. Vault store: folder password ----
{
    var path = store.CreateFolder("Secrets");
    var file = store.ReadFile(path);
    var payload = store.OpenUnprotected(file);
    payload.Tabs[0].Documents!.Add(new DocumentData { Title = "Bank", Content = "hunter2" });

    var key = SecretKey.Create("folder-pass", fast);
    store.ApplyPayload(file, payload, key, "my hint");
    store.Save(path, file);

    // The plaintext must not appear anywhere in the file.
    var onDisk = File.ReadAllText(path);
    Check("secret absent from disk", !onDisk.Contains("hunter2") && !onDisk.Contains("Bank"));
    Check("title readable while locked", onDisk.Contains("Secrets"));

    var header = store.ReadFile(path);
    Check("marked protected", header.Protection is not null && header.Payload is null);
    Check("hint stored", header.Protection!.Hint == "my hint");

    Check("wrong folder password rejected", !store.TryOpenProtected(header, "nope", out _, out _));

    var opened = store.TryOpenProtected(header, "folder-pass", out var k2, out var p2);
    Check("right folder password opens", opened && p2!.Tabs[0].Documents![0].Content == "hunter2");
    Check("key returned for reuse", k2 is not null);

    var listed = store.ListFolders().First(f => f.Title == "Secrets");
    Check("listed as protected without password", listed.IsProtected);

    // Renaming from the startup screen is a read-modify-write of a file whose
    // payload is ciphertext this code path never decrypts. The title has to
    // change and everything else has to come back byte for byte, or a rename
    // would quietly destroy the vault it was pointed at.
    var cipherBefore = header.Protection!.Data;
    var saltBefore = header.Protection!.Salt;
    var nonceBefore = header.Protection!.Nonce;
    var modifiedBefore = header.Modified;

    store.RenameFolder(path, "Renamed secrets");

    var renamed = store.ReadFile(path);
    Check("rename applied without a password", renamed.Title == "Renamed secrets", renamed.Title);

    // Deliberately null-safe rather than null-forgiving: a rename that dropped
    // the protection block entirely is the exact failure these checks exist to
    // catch, and it must report as a failure rather than crash the harness and
    // take every check after it down too.
    Check("rename kept the folder protected", renamed.Protection is not null && renamed.Payload is null);
    Check("rename left the ciphertext untouched", renamed.Protection?.Data == cipherBefore);
    Check("rename left the salt untouched", renamed.Protection?.Salt == saltBefore);
    Check("rename left the nonce untouched", renamed.Protection?.Nonce == nonceBefore);
    Check("rename kept the hint", renamed.Protection?.Hint == "my hint");
    Check("rename did not touch the modified time", renamed.Modified == modifiedBefore,
        $"{modifiedBefore:O} -> {renamed.Modified:O}");

    // The real proof: the original password still decrypts to the same content.
    Check("the vault still opens with the original password after a rename",
        store.TryOpenProtected(renamed, "folder-pass", out _, out var p3)
        && p3!.Tabs[0].Documents![0].Content == "hunter2");

    Check("the new title is readable while still locked",
        File.ReadAllText(path).Contains("Renamed secrets"));
    Check("renaming did not leak the contents",
        !File.ReadAllText(path).Contains("hunter2"));

    store.RenameFolder(path, "Secrets");
    Check("renamed back for the later checks",
        store.ReadFile(path).Title == "Secrets");
}

// ---- 5. Nested protection: a protected document inside a protected folder ----
{
    var path = store.CreateFolder("Nested");
    var file = store.ReadFile(path);
    var payload = store.OpenUnprotected(file);

    var docKey = SecretKey.Create("doc-pass", fast);
    var docBox = VaultCrypto.Encrypt(docKey, "inner secret", null);
    payload.Tabs[0].Documents!.Add(new DocumentData { Title = "Locked doc", Protection = docBox, Content = null });

    var folderKey = SecretKey.Create("outer-pass", fast);
    store.ApplyPayload(file, payload, folderKey);
    store.Save(path, file);

    Check("inner secret absent from disk", !File.ReadAllText(path).Contains("inner secret"));

    store.TryOpenProtected(store.ReadFile(path), "outer-pass", out _, out var p3);
    var doc = p3!.Tabs[0].Documents![0];
    Check("doc title visible after folder unlock", doc.Title == "Locked doc");
    Check("doc body still encrypted", doc.Content is null && doc.Protection is not null);
    Check("doc opens with its own password",
        VaultCrypto.TryOpen(doc.Protection!, "doc-pass", out _, out var inner) && inner == "inner secret");
    Check("doc rejects folder password", !VaultCrypto.TryOpen(doc.Protection!, "outer-pass", out _, out _));
}

// ---- 6. Protected tab hides document titles ----
{
    var path = store.CreateFolder("TabLock");
    var file = store.ReadFile(path);
    var payload = store.OpenUnprotected(file);

    var docs = new List<DocumentData> { new() { Title = "Very Secret Title", Content = "body" } };
    var tabKey = SecretKey.Create("tab-pass", fast);
    payload.Tabs[0].Protection = VaultCrypto.Encrypt(tabKey, JsonSerializer.Serialize(docs));
    payload.Tabs[0].Documents = null;

    store.ApplyPayload(file, payload, null);
    store.Save(path, file);

    Check("tab hides doc titles on disk", !File.ReadAllText(path).Contains("Very Secret Title"));

    var reopened = store.OpenUnprotected(store.ReadFile(path));
    Check("tab name still visible", reopened.Tabs[0].Title == "Main");
    Check("tab contents encrypted", reopened.Tabs[0].Documents is null);
    Check("tab opens with its password",
        VaultCrypto.TryOpen(reopened.Tabs[0].Protection!, "tab-pass", out _, out var tabJson)
        && JsonSerializer.Deserialize<List<DocumentData>>(tabJson!)![0].Title == "Very Secret Title");
}

// ---- 7. Repeated saves stay consistent and leave no temp files ----
{
    var path = store.CreateFolder("Atomic");
    for (var i = 0; i < 5; i++)
    {
        var f = store.ReadFile(path);
        var p = store.OpenUnprotected(f);
        p.Tabs[0].Documents!.Add(new DocumentData { Title = "d" + i, Content = "c" + i });
        store.ApplyPayload(f, p, null);
        store.Save(path, f);
    }
    var final = store.OpenUnprotected(store.ReadFile(path));
    Check("repeated saves accumulate", final.Tabs[0].Documents!.Count == 5);
    Check("no temp files left", !Directory.EnumerateFiles(root, "*.tmp").Any());
}

// ---- 8. Unique filenames for duplicate titles ----
{
    var a = store.CreateFolder("Same Name");
    var b = store.CreateFolder("Same Name");
    Check("duplicate titles get distinct files", a != b && File.Exists(a) && File.Exists(b));

    var slashy = store.CreateFolder("weird/name:with*chars");
    Check("unsafe title sanitized", File.Exists(slashy), Path.GetFileName(slashy));
}

// ---- 9. Whitespace-delimited token selection (double-click) ----
{
    string Sel(string text, int anchor) =>
        TextTokens.TryFindToken(text, anchor, out var a, out var b) ? text[a..b] : "<none>";

    // The whole point: punctuation must not split a password.
    const string pw = "Y*jSz]&Aa}h@h2*qHU(&2L-u";
    var line = "password: " + pw + " (work)";
    Check("token spans punctuation", Sel(line, line.IndexOf(pw) + 5) == pw, Sel(line, line.IndexOf(pw) + 5));
    Check("token from its first char", Sel(line, line.IndexOf(pw)) == pw);
    Check("token from its last char", Sel(line, line.IndexOf(pw) + pw.Length - 1) == pw);
    Check("caret just past token still selects it", Sel(line, line.IndexOf(pw) + pw.Length) == pw);

    // Spaces are the only delimiter, and are excluded.
    Check("leading label token", Sel(line, 2) == "password:", Sel(line, 2));
    Check("parenthesised token kept whole", Sel(line, line.Length - 3) == "(work)", Sel(line, line.Length - 3));

    // Line boundaries: a newline delimits like a space.
    const string multi = "alpha beta\ngamma delta";
    Check("start of line", Sel(multi, 11) == "gamma", Sel(multi, 11));
    Check("end of line", Sel(multi, 8) == "beta", Sel(multi, 8));
    Check("last token of text", Sel(multi, 20) == "delta", Sel(multi, 20));
    Check("newline is a delimiter, not content", !Sel(multi, 11).Contains('\n'));

    // Tabs delimit too.
    Check("tab delimits", Sel("aa\tbb", 4) == "bb", Sel("aa\tbb", 4));

    // Caret semantics: a caret at a token's trailing edge belongs to that
    // token, so it attaches leftwards. Only a caret with whitespace on both
    // sides has no token. (Double-click never relies on this — it goes through
    // TryExpandToToken, which rejects whitespace-only selections outright.)
    Check("caret at trailing edge attaches left", Sel("aa  bb", 2) == "aa", Sel("aa  bb", 2));
    Check("caret between spaces yields no token", Sel("aa  bb", 3) == "<none>", Sel("aa  bb", 3));
    Check("empty text yields no token", Sel("", 0) == "<none>");
    Check("all-space text yields no token", Sel("   ", 1) == "<none>");

    // Out-of-range anchors must clamp rather than throw.
    Check("negative anchor clamps", Sel("abc", -5) == "abc");
    Check("overlong anchor clamps", Sel("abc", 999) == "abc");

    // Single-token and single-char documents.
    Check("whole text is one token", Sel("solo", 2) == "solo");
    Check("single character", Sel("x", 0) == "x");

    // Expanding an existing selection is what the double-click path uses.
    string Expand(string text, int lo, int hi) =>
        TextTokens.TryExpandToToken(text, lo, hi, out var a, out var b) ? text[a..b] : "<none>";

    // Simulates TextBox having already word-selected "Aa" inside the password.
    var inner = line.IndexOf("Aa", StringComparison.Ordinal);
    Check("expands a word-selection out to the token", Expand(line, inner, inner + 2) == pw,
        Expand(line, inner, inner + 2));
    Check("expand is idempotent",
        Expand(line, line.IndexOf(pw), line.IndexOf(pw) + pw.Length) == pw);
    Check("expand from empty selection uses the caret", Expand(line, 2, 2) == "password:");
    Check("expand ignores reversed selections", Expand(line, inner + 2, inner) == pw);

    // A selection covering only spaces must not grab a neighbour.
    Check("whitespace-only selection expands to nothing", Expand("aa   bb", 2, 5) == "<none>",
        Expand("aa   bb", 2, 5));
}

// ---- 10. Vault files must be plain UTF-8, no BOM ----
{
    var path = store.CreateFolder("BomCheck");
    var bytes = File.ReadAllBytes(path);
    Check("no UTF-8 BOM on disk",
        !(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF));

    // The format is advertised as hand-inspectable, so a stock parser must cope.
    var parsed = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
    Check("parses as plain JSON", parsed.RootElement.GetProperty("title").GetString() == "BomCheck");

    // Vaults written by earlier builds carry a BOM; those must still open.
    var withBom = Path.Combine(root, "legacy-bom" + VaultStore.Extension);
    File.WriteAllBytes(withBom,
        new byte[] { 0xEF, 0xBB, 0xBF }.Concat(File.ReadAllBytes(path)).ToArray());
    var legacy = store.ReadFile(withBom);
    Check("legacy BOM file still opens", legacy.Title == "BomCheck", legacy.Title);
    Check("legacy BOM file contents intact",
        store.OpenUnprotected(legacy).Tabs.Count == 1);
}

// ---- 11. Settings persistence ----
{
    var cfgDir = Path.Combine(root, "config");
    var cfg = Path.Combine(cfgDir, "settings.json");

    var svc = new SettingsService(cfg);
    Check("defaults when no file exists", svc.Current.Theme == "Dark"
        && svc.Current.IdleLockMinutes == 10
        && svc.Current.CopyPasswordOnInsert);
    Check("default idle timeout is 10 minutes", svc.IdleTimeout == TimeSpan.FromMinutes(10));

    svc.Current.Theme = "Sepia";
    svc.Current.IdleLockMinutes = 3;
    svc.Current.CopyPasswordOnInsert = false;
    svc.Current.Window = new WindowPlacement
        { X = -1280, Y = 40, Width = 1000, Height = 720, IsMaximized = false, IsValid = true };
    svc.Save();

    Check("settings file written", File.Exists(cfg));
    Check("settings file has no BOM", File.ReadAllBytes(cfg)[0] != 0xEF);

    var reloaded = new SettingsService(cfg);
    Check("theme round trips", reloaded.Current.Theme == "Sepia", reloaded.Current.Theme);
    Check("idle minutes round trip", reloaded.Current.IdleLockMinutes == 3);
    Check("copy-on-insert round trips", !reloaded.Current.CopyPasswordOnInsert);
    Check("negative X round trips (left-hand monitor)", reloaded.Current.Window.X == -1280,
        $"{reloaded.Current.Window.X}");
    Check("window size round trips",
        reloaded.Current.Window.Width == 1000 && reloaded.Current.Window.Height == 720);

    // Hand-edited or corrupt files must not stop the app starting.
    File.WriteAllText(cfg, "{ this is not json");
    var broken = new SettingsService(cfg);
    Check("corrupt settings fall back to defaults", broken.Current.Theme == "Dark");

    File.WriteAllText(cfg, "{\"idleLockMinutes\": -5, \"theme\": \"  \"}");
    var clamped = new SettingsService(cfg);
    Check("negative idle clamped to zero", clamped.Current.IdleLockMinutes == 0,
        $"{clamped.Current.IdleLockMinutes}");
    Check("blank theme falls back", clamped.Current.Theme == "Dark", clamped.Current.Theme);
    Check("zero idle means no idle locking", clamped.IdleTimeout == TimeSpan.Zero);

    // A tiny saved window would be unusable and unrecoverable without editing JSON.
    File.WriteAllText(cfg, "{\"window\":{\"w\":10,\"h\":10,\"valid\":true}}");
    var tiny = new SettingsService(cfg);
    Check("absurd window size rejected", !tiny.Current.Window.IsValid);

    // Editor font size: the same clamping, for the same reason. A zero or
    // negative size would leave an editor with no visible text and no way back
    // except editing JSON.
    Check("font size defaults to 14", new AppSettings().EditorFontSize == 14);

    File.WriteAllText(cfg, "{\"editorFontSize\": 0}");
    Check("zero font size clamped up",
        new SettingsService(cfg).Current.EditorFontSize == TypographyManager.MinSize,
        $"{new SettingsService(cfg).Current.EditorFontSize}");

    File.WriteAllText(cfg, "{\"editorFontSize\": -12}");
    Check("negative font size clamped up",
        new SettingsService(cfg).Current.EditorFontSize == TypographyManager.MinSize);

    File.WriteAllText(cfg, "{\"editorFontSize\": 900}");
    Check("absurd font size clamped down",
        new SettingsService(cfg).Current.EditorFontSize == TypographyManager.MaxSize,
        $"{new SettingsService(cfg).Current.EditorFontSize}");

    File.WriteAllText(cfg, "{\"editorFontSize\": 18}");
    var sized = new SettingsService(cfg);
    Check("a sensible font size is kept", sized.Current.EditorFontSize == 18,
        $"{sized.Current.EditorFontSize}");
    sized.Save();
    Check("font size survives a round trip",
        new SettingsService(cfg).Current.EditorFontSize == 18);

    Check("NaN font size falls back to the default",
        TypographyManager.Clamp(double.NaN) == TypographyManager.DefaultSize);
}

// ---- 12. Theme palettes ----
{
    Check("several themes offered", ThemeManager.Available.Count >= 4,
        $"{ThemeManager.Available.Count}");
    Check("dark is the default", ThemeManager.Default.Key == "Dark");
    Check("unknown theme falls back", ThemeManager.Resolve("nope").Key == "Dark");
    Check("resolution is case-insensitive", ThemeManager.Resolve("sEpIa").Key == "Sepia");
    Check("both light and dark themes exist",
        ThemeManager.Available.Any(t => t.IsDark) && ThemeManager.Available.Any(t => !t.IsDark));
    Check("theme keys are unique",
        ThemeManager.Available.Select(t => t.Key).Distinct().Count() == ThemeManager.Available.Count);

    // Every colour must parse, or applying the theme would throw at runtime.
    // Only the built-ins are held to the contrast standard: a user-defined
    // palette is warned about in the editor and then respected.
    foreach (var t in ThemeManager.BuiltIn)
    {
        var colours = new[]
        {
            t.Background, t.Surface, t.SurfaceRaised, t.SurfaceHover, t.Border,
            t.Text, t.TextMuted, t.TextFaint,
            t.Accent, t.AccentSolid, t.AccentDim, t.Danger, t.Warn, t.Good,
        };
        var ok = colours.All(c => Avalonia.Media.Color.TryParse(c, out _));
        Check($"theme '{t.Key}' colours all parse", ok);

        // Text on the page background has to be readable; a theme that fails
        // this is worse than no theme at all.
        var contrast = t.BodyContrast;
        Check($"theme '{t.Key}' text contrast >= 7:1",
            contrast >= ColorMath.BodyTextTarget, $"{contrast:F1}:1");

        var mutedContrast = t.MutedContrast;
        Check($"theme '{t.Key}' muted text contrast >= 3:1",
            mutedContrast >= ColorMath.MutedTextTarget, $"{mutedContrast:F1}:1");
    }
}

// ---- 13. Contrast maths ----
{
    // Anchored on values fixed by the WCAG definition, so a broken rewrite of
    // the formula cannot quietly agree with itself.
    Check("black on white is 21:1",
        Math.Abs(ColorMath.Contrast("#000000", "#FFFFFF") - 21.0) < 0.01,
        $"{ColorMath.Contrast("#000000", "#FFFFFF"):F2}");
    Check("a colour against itself is 1:1",
        Math.Abs(ColorMath.Contrast("#3A6EA5", "#3A6EA5") - 1.0) < 0.001);
    Check("contrast is symmetric",
        Math.Abs(ColorMath.Contrast("#101010", "#D0D0D0")
                 - ColorMath.Contrast("#D0D0D0", "#101010")) < 1e-9);

    // The anchors above are all invariant under any monotonic channel curve —
    // black is 0 and white is 1 whatever the exponent — so they cannot tell a
    // correct sRGB linearisation from a plain gamma. These mid-tones can: a
    // gamma of 2.2 gives 3.896 and 7.935 for the two pairs below.
    var midGrey = ColorMath.Contrast("#808080", "#FFFFFF");
    Check("mid grey on white matches the sRGB curve", Math.Abs(midGrey - 3.9494) < 0.001,
        $"{midGrey:F4}");

    var accentOnPage = ColorMath.Contrast("#6EA8FE", "#16181D");
    Check("the Dark accent on its page matches the sRGB curve",
        Math.Abs(accentOnPage - 7.3532) < 0.001, $"{accentOnPage:F4}");

    // An unparseable colour must read as the worst case, not the best.
    Check("garbage colour scores 1:1", ColorMath.Contrast("not-a-colour", "#FFFFFF") == 1.0);
}

// ---- 14. Custom themes ----
{
    var cfg = Path.Combine(root, "themed", "settings.json");
    Directory.CreateDirectory(Path.GetDirectoryName(cfg)!);

    var mine = new CustomTheme
    {
        Name = "Ocean",
        IsDark = true,
        Background = "#0B1E2D", Surface = "#12293C", Text = "#E8F1F8",
        TextMuted = "#93B0C4", Accent = "#4FC3F7", AccentSolid = "#0277BD",
    };

    var svc = new SettingsService(cfg);
    svc.Current.CustomThemes.Add(mine);
    svc.Current.Theme = "Ocean";
    svc.Save();

    Check("custom theme registered on save",
        ThemeManager.Available.Any(t => t.Key == "Ocean"));
    Check("custom theme marked as custom", ThemeManager.Resolve("Ocean").IsCustom);
    Check("built-ins are not marked custom", ThemeManager.BuiltIn.All(t => !t.IsCustom));
    Check("custom theme resolves by name",
        ThemeManager.Resolve("Ocean").Background == "#0B1E2D",
        ThemeManager.Resolve("Ocean").Background);
    Check("unset colours fall back to the default palette's",
        ThemeManager.Resolve("Ocean").Danger == "#EF6C6C",
        ThemeManager.Resolve("Ocean").Danger);

    // Round trip through disk.
    var reloaded = new SettingsService(cfg);
    Check("custom theme survives reload", reloaded.Current.CustomThemes.Count == 1,
        $"{reloaded.Current.CustomThemes.Count}");
    Check("custom theme selection survives reload", reloaded.Current.Theme == "Ocean",
        reloaded.Current.Theme);
    Check("custom colours survive reload",
        reloaded.Current.CustomThemes[0].Background == "#0B1E2D",
        reloaded.Current.CustomThemes[0].Background);

    // A custom theme is allowed to be unreadable — that is the whole point of
    // warning rather than blocking — but it must still load and apply.
    var harsh = ThemePalette.FromCustom(new CustomTheme
    {
        Name = "Harsh", Text = "#303030", Background = "#2A2A2A",
    });
    Check("a low-contrast custom theme is still a valid theme",
        harsh.BodyContrast < ColorMath.BodyTextTarget, $"{harsh.BodyContrast:F1}:1");

    // Hostile settings files: a theme that shadows a built-in, a duplicate, and
    // a nameless one all have to be dropped rather than shadow or crash.
    File.WriteAllText(cfg, """
    {
      "theme": "Dark",
      "customThemes": [
        { "name": "Dark", "background": "#FF0000" },
        { "name": "Twin", "background": "#00FF00" },
        { "name": "twin", "background": "#0000FF" },
        { "name": "   ", "background": "#FFFF00" }
      ]
    }
    """);

    var hostile = new SettingsService(cfg);
    Check("a custom theme cannot shadow a built-in",
        ThemeManager.Resolve("Dark").Background == ThemeManager.Default.Background,
        ThemeManager.Resolve("Dark").Background);
    Check("duplicate custom names are dropped",
        ThemeManager.Custom.Count(t => string.Equals(t.Key, "Twin", StringComparison.OrdinalIgnoreCase)) == 1);
    Check("the first duplicate wins",
        ThemeManager.Resolve("Twin").Background == "#00FF00",
        ThemeManager.Resolve("Twin").Background);
    Check("nameless themes are dropped", ThemeManager.Custom.Count == 1,
        $"{ThemeManager.Custom.Count}");
    Check("the dropped entries are not written back",
        hostile.Current.CustomThemes.Count == 1, $"{hostile.Current.CustomThemes.Count}");

    // Selecting a theme that no longer exists must land somewhere real.
    File.WriteAllText(cfg, "{\"theme\": \"Deleted\", \"customThemes\": []}");
    var orphaned = new SettingsService(cfg);
    Check("a deleted theme falls back to the default", orphaned.Current.Theme == "Dark",
        orphaned.Current.Theme);

    // ThemePalette is a record, so equality compares every field — including
    // the lazily-cached swatch brushes. The settings picker is a ListBox, and
    // its SelectedItem is matched by equality, so a palette that stops equalling
    // itself once it has been drawn would silently deselect the current theme.
    var a = ThemePalette.FromCustom(mine);
    var b = ThemePalette.FromCustom(mine);
    _ = a.PageSwatch;
    _ = a.SurfaceSwatch;
    _ = a.AccentSwatch;
    Check("drawing a palette does not change its equality", a == b);

    // ---- Startup background ------------------------------------------------
    //
    // The background settings are words rather than numbers so the file stays
    // hand-editable, which means they arrive as untrusted strings and every one
    // of them has to survive nonsense.

    var scenic = new CustomTheme
    {
        Name = "Scenic",
        Background = "#101014",
        BackgroundMode = "gradient",
        GradientTo = "#402060",
        GradientDirection = "diagonalUp",
        BackgroundImage = "/tmp/wall.png",
        BackgroundImageFit = "tile",
    };

    var bgCfg = Path.Combine(root, "bg", "settings.json");
    Directory.CreateDirectory(Path.GetDirectoryName(bgCfg)!);
    var bgSvc = new SettingsService(bgCfg);
    bgSvc.Current.CustomThemes.Add(scenic);
    bgSvc.Save();

    var bgBack = new SettingsService(bgCfg).Current.CustomThemes[0];
    Check("background mode survives reload", bgBack.BackgroundMode == "gradient",
        bgBack.BackgroundMode);
    Check("gradient colour survives reload", bgBack.GradientTo == "#402060", bgBack.GradientTo);
    Check("gradient direction survives reload", bgBack.GradientDirection == "diagonalUp",
        bgBack.GradientDirection);
    Check("image path survives reload", bgBack.BackgroundImage == "/tmp/wall.png",
        bgBack.BackgroundImage);
    Check("image fit survives reload", bgBack.BackgroundImageFit == "tile",
        bgBack.BackgroundImageFit);

    // Through the runtime palette and back, which is the path the theme editor
    // actually takes on save.
    var scenicPalette = ThemePalette.FromCustom(scenic);
    Check("mode parses into the palette",
        scenicPalette.BackgroundMode == StartupBackgroundMode.Gradient,
        scenicPalette.BackgroundMode.ToString());
    Check("direction parses into the palette",
        scenicPalette.GradientDirection == GradientDirection.DiagonalUp,
        scenicPalette.GradientDirection.ToString());
    Check("fit parses into the palette",
        scenicPalette.BackgroundImageFit == BackgroundImageFit.Tile,
        scenicPalette.BackgroundImageFit.ToString());

    var scenicBack = scenicPalette.ToCustom();
    Check("mode round-trips back to its stored word",
        scenicBack.BackgroundMode == "gradient", scenicBack.BackgroundMode);
    Check("direction round-trips back to its stored word",
        scenicBack.GradientDirection == "diagonalUp", scenicBack.GradientDirection);
    Check("fit round-trips back to its stored word",
        scenicBack.BackgroundImageFit == "tile", scenicBack.BackgroundImageFit);

    // A palette equality check, for the same reason as the swatch one above:
    // the settings picker matches SelectedItem by equality, so two themes that
    // differ only in their background must not compare equal.
    Check("two palettes with the same background are equal",
        scenicPalette == ThemePalette.FromCustom(scenic));
    Check("a background mode difference makes two palettes unequal",
        scenicPalette != scenicPalette with { BackgroundMode = StartupBackgroundMode.Image });
    Check("an image path difference makes two palettes unequal",
        scenicPalette != scenicPalette with { BackgroundImage = "/tmp/other.png" });

    // Every value round-trips through its stored word.
    //
    // Checking a couple of representative values is not enough here: an earlier
    // version of these tests parsed "diagonalUp" and the unknown-value
    // fallbacks, and never once parsed the literal "horizontal" — so a
    // ParseDirection that mapped horizontal onto vertical passed the lot.
    foreach (var mode in Enum.GetValues<StartupBackgroundMode>())
        Check($"the mode {mode} round-trips through its stored word",
            BackgroundStyle.ParseMode(BackgroundStyle.Format(mode)) == mode,
            BackgroundStyle.Format(mode));

    foreach (var dir in Enum.GetValues<GradientDirection>())
        Check($"the direction {dir} round-trips through its stored word",
            BackgroundStyle.ParseDirection(BackgroundStyle.Format(dir)) == dir,
            BackgroundStyle.Format(dir));

    foreach (var fit in Enum.GetValues<BackgroundImageFit>())
        Check($"the fit {fit} round-trips through its stored word",
            BackgroundStyle.ParseFit(BackgroundStyle.Format(fit)) == fit,
            BackgroundStyle.Format(fit));

    // Nonsense from a hand-edited file falls back rather than throwing, the
    // same way an unparseable colour does.
    Check("an unknown mode falls back to solid",
        BackgroundStyle.ParseMode("wallpaper") == StartupBackgroundMode.Solid);
    Check("a null mode falls back to solid",
        BackgroundStyle.ParseMode(null) == StartupBackgroundMode.Solid);
    Check("an unknown direction falls back to vertical",
        BackgroundStyle.ParseDirection("sideways") == GradientDirection.Vertical);
    Check("an unknown fit falls back to stretch",
        BackgroundStyle.ParseFit("zoom") == BackgroundImageFit.Stretch);
    Check("mode parsing ignores case and padding",
        BackgroundStyle.ParseMode("  Gradient ") == StartupBackgroundMode.Gradient);
    // Both spellings, since the app says "Centred" and the file says "center".
    Check("either spelling of centre is accepted",
        BackgroundStyle.ParseFit("centre") == BackgroundImageFit.Center
        && BackgroundStyle.ParseFit("center") == BackgroundImageFit.Center);

    // Loading is allowed to fail, never to throw — the path comes from a file
    // the user may have edited, naming something that may not be there.
    Check("a missing image does not load", !StartupBackground.CanLoad("/no/such/file.png"));
    Check("a blank path does not load", !StartupBackground.CanLoad(""));
    Check("a null path does not load", !StartupBackground.CanLoad(null));
    var notImage = Path.Combine(root, "bg", "notes.txt");
    File.WriteAllText(notImage, "plain text, not a picture");
    Check("a non-image file does not load", !StartupBackground.CanLoad(notImage));

    // Endpoints are the whole of what a direction means, so they are asserted
    // directly as well as through the rendered pixels in the UI harness.
    Check("vertical runs top to bottom",
        StartupBackground.Endpoints(GradientDirection.Vertical)
            == (new Point(0, 0), new Point(0, 1)));
    Check("horizontal runs left to right",
        StartupBackground.Endpoints(GradientDirection.Horizontal)
            == (new Point(0, 0), new Point(1, 0)));
    Check("the two diagonals are not the same line",
        StartupBackground.Endpoints(GradientDirection.DiagonalDown)
            != StartupBackground.Endpoints(GradientDirection.DiagonalUp));

    // Leave the registry clean for anything that runs after this.
    ThemeManager.SetCustomThemes(null);
    Check("custom themes can be cleared", ThemeManager.Available.Count == ThemeManager.BuiltIn.Count);
}

// ---- Storage locations ----
{
    var app = Path.Combine(root, "app");
    Directory.CreateDirectory(app);

    var pointer = Path.Combine(app, AppPaths.PointerFileName);

    // No pointer file at all is the state every existing install is in, and it
    // has to keep resolving to exactly where the data already is.
    var bare = AppPaths.Resolve(app);
    Check("no pointer file uses the default vault directory",
        bare.DataDirectory == AppPaths.DefaultDataDirectory, bare.DataDirectory);
    Check("no pointer file uses the default settings file",
        bare.SettingsFile == AppPaths.DefaultSettingsFile, bare.SettingsFile);
    Check("nothing reports as configured",
        !bare.DataDirectoryIsConfigured && !bare.SettingsFileIsConfigured);
    Check("no pointer file is not an error", bare.PointerError is null);

    // A relative path is what makes the application folder movable.
    File.WriteAllText(pointer, """{"dataDirectory": "Data/Folders"}""");
    var relative = AppPaths.Resolve(app);
    Check("a relative path resolves against the application directory",
        relative.DataDirectory == Path.Combine(app, "Data", "Folders"), relative.DataDirectory);

    // Each key falls back on its own: relocating vaults must not drag the
    // settings file somewhere the user never asked for.
    Check("an absent key keeps its default",
        relative.SettingsFile == AppPaths.DefaultSettingsFile, relative.SettingsFile);
    Check("only the named path reports as configured",
        relative.DataDirectoryIsConfigured && !relative.SettingsFileIsConfigured);

    // A blank value is a hand-edit that means "unset", not "the app directory".
    File.WriteAllText(pointer, """{"dataDirectory": "   "}""");
    Check("a blank path falls back to the default",
        AppPaths.Resolve(app).DataDirectory == AppPaths.DefaultDataDirectory);

    // The important failure mode: a corrupt pointer must not lose the vaults.
    File.WriteAllText(pointer, "{ this is not json");
    var broken = AppPaths.Resolve(app);
    Check("a corrupt pointer falls back to the defaults",
        broken.DataDirectory == AppPaths.DefaultDataDirectory
        && broken.SettingsFile == AppPaths.DefaultSettingsFile);
    Check("a corrupt pointer is reported rather than swallowed",
        broken.PointerError is not null, broken.PointerError);

    File.Delete(pointer);

    // A default location must be absolute even when the XDG directory does not
    // exist yet. GetFolderPath returns "" for a missing one on Unix, and
    // combining that with "SoWrite/Folders" yields a relative path — which puts
    // the vaults under the working directory, so they appear to move depending
    // on where the app was launched from. A fresh account has no ~/.local/share.
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var missing = Path.Combine(root, "not-created-yet");

        Environment.SetEnvironmentVariable("XDG_DATA_HOME", missing);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", missing);
        try
        {
            Check("a missing XDG data directory still yields an absolute path",
                Path.IsPathRooted(AppPaths.DefaultDataDirectory), AppPaths.DefaultDataDirectory);
            Check("a missing XDG config directory still yields an absolute path",
                Path.IsPathRooted(AppPaths.DefaultSettingsFile), AppPaths.DefaultSettingsFile);
            Check("the configured location is still honoured",
                AppPaths.DefaultDataDirectory.StartsWith(missing, StringComparison.Ordinal),
                AppPaths.DefaultDataDirectory);

            // The services must not keep their own copy of the broken maths.
            Check("the vault store agrees with the default",
                new VaultStore(AppPaths.DefaultDataDirectory).RootDirectory
                    == AppPaths.DefaultDataDirectory);
            Check("the settings service agrees with the default",
                new SettingsService().FilePath == AppPaths.DefaultSettingsFile);

            // With XDG unset entirely, the spec's own default under $HOME wins.
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", null);
            Check("no XDG variable falls back under the home directory",
                AppPaths.DefaultDataDirectory.StartsWith(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    StringComparison.Ordinal),
                AppPaths.DefaultDataDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", configHome);
        }
    }

    // Expansion — both forms anyone hand-editing this file would reach for.
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    Check("a bare tilde expands", AppPaths.Expand("~") == home);
    Check("a tilde path expands", AppPaths.Expand("~/vaults") == Path.Combine(home, "vaults"));
    Check("a tilde mid-path is left alone", AppPaths.Expand("/opt/~/x") == "/opt/~/x");
    Environment.SetEnvironmentVariable("SOWRITE_TEST_DIR", "/srv/vaults");
    Check("$VAR expands", AppPaths.Expand("$SOWRITE_TEST_DIR/a") == "/srv/vaults/a");
    Check("${VAR} expands", AppPaths.Expand("${SOWRITE_TEST_DIR}/a") == "/srv/vaults/a");
    // Collapsing an undefined variable to nothing would point the app at "/a"
    // and quietly create a second, empty vault directory.
    Check("an undefined variable is left as written",
        AppPaths.Expand("$SOWRITE_NOT_SET/a") == "$SOWRITE_NOT_SET/a");
    Check("a lone dollar is not a variable", AppPaths.Expand("/a/$/b") == "/a/$/b");
    Check("a trailing dollar is not a variable", AppPaths.Expand("/a/b$") == "/a/b$");
    // Names start with a letter or underscore, as in the shell, so a path
    // segment like "Budget $2026" is not a broken reference to a variable.
    Check("a dollar before a digit is literal", AppPaths.Expand("/a/Budget $2026") == "/a/Budget $2026");
    Check("$$ is an escaped literal dollar", AppPaths.Expand("/a/My $$tuff") == "/a/My $tuff");

    // Malformed and unsupported forms are reported, not taken literally — left
    // alone they become directories actually named "${VAR" or "~someone".
    AppPaths.Expand("${MYVAULTS/data", out var unterminated);
    Check("an unterminated ${ is reported", unterminated is not null, unterminated);
    AppPaths.Expand("~someone/vaults", out var tildeUser);
    Check("~user is reported as unsupported", tildeUser is not null, tildeUser);
    AppPaths.Expand("~/vaults", out var tildeOk);
    Check("~/ is still fine", tildeOk is null, tildeOk);
    Environment.SetEnvironmentVariable("SOWRITE_TEST_DIR", null);

    // An unexpanded variable must not be taken literally. A desktop session
    // routinely lacks a variable that is set in a shell rc, and treating
    // "$MYVAULTS/data" as a relative path creates a directory actually named
    // "$MYVAULTS" under the app folder, reports it as a location the user
    // chose, and shows an empty folder list while their vaults sit elsewhere.
    File.WriteAllText(pointer, """{"dataDirectory": "$SOWRITE_NOT_SET/data"}""");
    var unset = AppPaths.Resolve(app);
    Check("an unset variable falls back to the default",
        unset.DataDirectory == AppPaths.DefaultDataDirectory, unset.DataDirectory);
    Check("an unset variable is not reported as a chosen location",
        !unset.DataDirectoryIsConfigured);
    Check("an unset variable is explained", unset.PointerError is not null, unset.PointerError);
    Check("no directory named after the variable was invented",
        !Directory.Exists(Path.Combine(app, "$SOWRITE_NOT_SET")));

    // A directory whose NAME contains a dollar is a real path, not a variable
    // reference. It reaches WritePointer from the folder picker, and the pointer
    // it produces must describe that same directory — re-reading through
    // expansion would either reject it or silently rewrite it to somewhere else,
    // after the user's vaults had already been moved into it.
    {
        var dollarDir = Path.Combine(root, "My $tuff", "Folders");
        var committed = AppPaths.WritePointer(dollarDir, null, app);

        Check("a written pointer describes the directory it was given",
            AppPaths.SamePath(committed.DataDirectory, dollarDir), committed.DataDirectory);
        Check("and reports it as configured", committed.DataDirectoryIsConfigured);

        // The same for a name that looks like a variable which IS set: expansion
        // would rewrite it into a completely different, real-looking path.
        var homeish = Path.Combine(root, "$HOME-backup", "Folders");
        var committedHome = AppPaths.WritePointer(homeish, null, app);
        Check("a directory named after a set variable is not rewritten",
            AppPaths.SamePath(committedHome.DataDirectory, homeish), committedHome.DataDirectory);

        // The half that was missed the first time: WritePointer returning the
        // right value only protects the CURRENT process. The next launch reads
        // the file back through Resolve, which expands — so a picked path with
        // a dollar in it has to survive the round trip, or the vaults are moved
        // somewhere the app stops looking.
        var reread = AppPaths.Resolve(app);
        Check("a dollar in a picked path survives a restart",
            AppPaths.SamePath(reread.DataDirectory, homeish), reread.DataDirectory);
        Check("and is not reported as an error", reread.PointerError is null, reread.PointerError);

        var committedDollar = AppPaths.WritePointer(dollarDir, null, app);
        var rereadDollar = AppPaths.Resolve(app);
        Check("an unset-looking name survives a restart too",
            AppPaths.SamePath(rereadDollar.DataDirectory, dollarDir), rereadDollar.DataDirectory);
        Check("it is still reported as a chosen location",
            rereadDollar.DataDirectoryIsConfigured && rereadDollar.PointerError is null);

        AppPaths.WritePointer(null, null, app);
    }

    // A variable that IS set still works.
    Environment.SetEnvironmentVariable("SOWRITE_TEST_ROOT", Path.Combine(root, "via-env"));
    File.WriteAllText(pointer, """{"dataDirectory": "$SOWRITE_TEST_ROOT/data"}""");
    var viaEnv = AppPaths.Resolve(app);
    Check("a set variable resolves",
        viaEnv.DataDirectory == Path.Combine(root, "via-env", "data"), viaEnv.DataDirectory);
    Check("a set variable is not an error", viaEnv.PointerError is null, viaEnv.PointerError);
    Environment.SetEnvironmentVariable("SOWRITE_TEST_ROOT", null);

    File.Delete(pointer);

    // Writing, and the round trip back through Resolve.
    var inside = Path.Combine(app, "Data", "Folders");
    var outside = Path.Combine(root, "elsewhere", "Folders");

    AppPaths.WritePointer(inside, null, app);
    Check("a path inside the app directory is stored relative",
        File.ReadAllText(pointer).Contains("\"Data/Folders\"")
        || File.ReadAllText(pointer).Contains(@"Data\\Folders"), File.ReadAllText(pointer));
    Check("a written pointer round trips",
        AppPaths.Resolve(app).DataDirectory == inside);

    AppPaths.WritePointer(outside, null, app);
    Check("a path outside the app directory is stored absolute",
        File.ReadAllText(pointer).Contains(outside), File.ReadAllText(pointer));
    Check("an outside path round trips", AppPaths.Resolve(app).DataDirectory == outside);

    // "Back to defaults" should leave no trace behind, so a later change to the
    // default location is picked up rather than frozen in.
    AppPaths.WritePointer(null, null, app);
    Check("clearing both paths removes the pointer file", !File.Exists(pointer));

    AppPaths.WritePointer(inside, Path.Combine(app, "Data", "settings.json"), app);
    Check("a portable layout reports as portable", AppPaths.Resolve(app).IsPortable);

    // The production shape. AppContext.BaseDirectory always ends in a directory
    // separator, and the old prefix test compared against `root + separator` —
    // so it never matched, every portable path was written out absolute, and
    // copying the application folder to another machine pointed it back at the
    // original one. The tests missed it because they all passed an app
    // directory without the trailing separator.
    var appWithSeparator = app + Path.DirectorySeparatorChar;

    AppPaths.WritePointer(
        AppPaths.PortableDataDirectory(appWithSeparator),
        AppPaths.PortableSettingsFile(appWithSeparator),
        appWithSeparator);

    var portableText = File.ReadAllText(pointer);
    Check("a trailing separator on the app directory still stores paths relative",
        !portableText.Contains(app), portableText);
    Check("the portable layout round trips through a trailing separator",
        AppPaths.Resolve(appWithSeparator).DataDirectory
            == Path.GetFullPath(AppPaths.PortableDataDirectory(app)),
        AppPaths.Resolve(appWithSeparator).DataDirectory);
    Check("it is still recognised as portable",
        AppPaths.Resolve(appWithSeparator).IsPortable);

    // The point of storing it relative: the folder can be moved wholesale.
    var moved = Path.Combine(root, "app-moved");
    Directory.CreateDirectory(moved);
    File.Copy(pointer, Path.Combine(moved, AppPaths.PointerFileName));
    Check("a moved application folder finds its own data",
        AppPaths.Resolve(moved).DataDirectory == Path.Combine(moved, "Data", "Folders"),
        AppPaths.Resolve(moved).DataDirectory);

    AppPaths.WritePointer(inside, Path.Combine(app, "Data", "settings.json"), app);
    AppPaths.WritePointer(outside, null, app);
    Check("a split layout does not report as portable", !AppPaths.Resolve(app).IsPortable);
    AppPaths.WritePointer(null, null, app);
}

// ---- Relocating stored data ----
{
    var from = Path.Combine(root, "move-from");
    var to = Path.Combine(root, "move-to");
    Directory.CreateDirectory(from);
    Directory.CreateDirectory(to);

    var a = new VaultStore(from);
    a.CreateFolder("Alpha");
    a.CreateFolder("Beta");
    File.WriteAllText(Path.Combine(from, "notes.txt"), "not a vault");

    var fromSettings = Path.Combine(from, "settings.json");
    var toSettings = Path.Combine(to, "settings.json");
    File.WriteAllText(fromSettings, """{"theme":"Dark"}""");

    var plan = StorageRelocator.Plan(from, to, fromSettings, toSettings);
    Check("the plan counts only vault files", plan.Files.Count == 2, string.Join(",", plan.Files));
    Check("the plan includes the settings file", plan.MovesSettings);
    Check("nothing collides in an empty destination", !plan.HasCollisions);
    Check("a clean plan validates", StorageRelocator.Validate(plan, to, toSettings) is null);

    // Moving onto itself is a no-op, not a self-destructive shuffle.
    var samePlan = StorageRelocator.Plan(from, from, fromSettings, fromSettings);
    Check("moving to the same location plans nothing", samePlan.IsEmpty);

    Check("a clean move reports no failure",
        StorageRelocator.Move(plan, from, to, fromSettings, toSettings) is null);
    Check("both vaults arrived", new VaultStore(to).ListFolders().Count == 2);
    Check("the source directory has no vaults left",
        !Directory.EnumerateFiles(from, "*" + VaultStore.Extension).Any());
    Check("the settings file arrived", File.Exists(toSettings) && !File.Exists(fromSettings));
    Check("an unrelated file is left alone", File.Exists(Path.Combine(from, "notes.txt")));

    // A collision must be refused BEFORE anything moves. Moving everything
    // except the colliding file would split the user's folders across two
    // directories with the app reading only one of them.
    var back = Path.Combine(root, "move-back");
    Directory.CreateDirectory(back);
    var clash = new VaultStore(back).CreateFolder("Alpha");
    var clashName = Path.GetFileName(clash);
    var otherAtSource = new VaultStore(back).CreateFolder("Unique to source");
    var destination = Path.Combine(to, clashName);
    var destinationBefore = File.ReadAllText(destination);

    var clashPlan = StorageRelocator.Plan(back, to);
    Check("a collision is planned for", clashPlan.Collisions.Contains(clashName),
        string.Join(",", clashPlan.Collisions));

    var refusal = StorageRelocator.Validate(clashPlan, to, null);
    Check("a colliding move is refused up front", refusal is not null, refusal);
    Check("the refusal names the colliding file", refusal?.Contains(clashName) == true, refusal);

    // Nothing may have moved, including the files that would not have collided.
    Check("the destination file was not overwritten",
        File.ReadAllText(destination) == destinationBefore);
    Check("the colliding source file stayed put", File.Exists(clash));
    Check("the non-colliding file was not moved either", File.Exists(otherAtSource));

    // A settings file at the destination counts as a collision even when there
    // is none at the source, because the caller writes preferences there either
    // way — the old code moved nothing, then overwrote it anyway.
    var lone = Path.Combine(root, "lone");
    Directory.CreateDirectory(lone);
    var existingSettings = Path.Combine(to, "settings.json");
    var themesBefore = File.ReadAllText(existingSettings);
    var lonePlan = StorageRelocator.Plan(lone, lone, Path.Combine(lone, "settings.json"), existingSettings);
    Check("an occupied settings destination is a collision", lonePlan.HasCollisions,
        string.Join(",", lonePlan.Collisions));
    Check("it is refused rather than overwritten",
        StorageRelocator.Validate(lonePlan, lone, existingSettings) is not null);
    Check("the destination settings file is untouched",
        File.ReadAllText(existingSettings) == themesBefore);

    // Rollback: a move that fails part-way must put everything back rather than
    // leave half the vaults at each location.
    var rbFrom = Path.Combine(root, "rb-from");
    var rbTo = Path.Combine(root, "rb-to");
    Directory.CreateDirectory(rbFrom);
    var rb = new VaultStore(rbFrom);
    for (var i = 0; i < 4; i++) rb.CreateFolder($"Folder {i}");
    var sourceNames = Directory.EnumerateFiles(rbFrom, "*" + VaultStore.Extension)
        .Select(Path.GetFileName).OrderBy(n => n).ToList();

    // Make the destination reject the write half-way: a file already there that
    // Plan never saw, which is exactly the mid-flight collision Move guards.
    Directory.CreateDirectory(rbTo);
    File.WriteAllText(Path.Combine(rbTo, sourceNames[2]!), "squatter");

    // The plan is taken BEFORE the squatter is noticed, which is what makes
    // this the mid-flight case rather than a collision Validate would catch.
    var rbPlan = StorageRelocator.Plan(rbFrom, rbTo);
    var failure = StorageRelocator.Move(rbPlan, rbFrom, rbTo);
    Check("a mid-flight collision fails the whole move", failure is not null, failure);

    var afterNames = Directory.EnumerateFiles(rbFrom, "*" + VaultStore.Extension)
        .Select(Path.GetFileName).OrderBy(n => n).ToList();
    Check("every vault was rolled back to the source",
        afterNames.SequenceEqual(sourceNames),
        $"{afterNames.Count} of {sourceNames.Count}");
    Check("the squatter file was not disturbed",
        File.ReadAllText(Path.Combine(rbTo, sourceNames[2]!)) == "squatter");
    Check("no vault was left at the destination",
        Directory.EnumerateFiles(rbTo, "*" + VaultStore.Extension).Count() == 1);
}

// ---- Rollback undoes exactly what was moved ----
{
    // A destination may legitimately already hold unrelated vaults — Validate
    // only refuses names that COLLIDE. Undoing a move by listing the
    // destination therefore swept those up too and dragged a vault the user
    // never touched into the source directory.
    var from = Path.Combine(root, "undo-from");
    var to = Path.Combine(root, "undo-to");

    var mine = new VaultStore(from);
    mine.CreateFolder("Mine A");
    mine.CreateFolder("Mine B");

    var stranger = new VaultStore(to).CreateFolder("Already there");
    var strangerName = Path.GetFileName(stranger);

    var plan = StorageRelocator.Plan(from, to);
    Check("an unrelated vault at the destination is not a collision",
        !plan.HasCollisions && plan.Files.Count == 2, string.Join(",", plan.Collisions));

    // The commit step fails, which must undo the move.
    var failed = StorageRelocator.Move(plan, from, to,
        commit: () => throw new IOException("pointer file could not be written"));

    Check("a failing commit fails the move", failed is not null, failed);
    Check("our vaults went back to the source",
        Directory.EnumerateFiles(from, "*" + VaultStore.Extension).Count() == 2,
        $"{Directory.EnumerateFiles(from, "*" + VaultStore.Extension).Count()}");
    Check("the unrelated vault stayed at the destination", File.Exists(stranger));
    Check("the unrelated vault was NOT dragged to the source",
        !File.Exists(Path.Combine(from, strangerName)));
    Check("the destination holds only the unrelated vault",
        Directory.EnumerateFiles(to, "*" + VaultStore.Extension).Count() == 1,
        $"{Directory.EnumerateFiles(to, "*" + VaultStore.Extension).Count()}");

    // And a commit that succeeds leaves everything moved.
    var committed = false;
    var ok = StorageRelocator.Move(StorageRelocator.Plan(from, to), from, to,
        commit: () => committed = true);

    Check("a successful commit completes the move", ok is null && committed, ok);
    Check("the destination now holds all three",
        Directory.EnumerateFiles(to, "*" + VaultStore.Extension).Count() == 3);
}

// ---- Directories are not world-readable ----
if (!OperatingSystem.IsWindows())
{
    // Vault CONTENTS are encrypted, but a vault's filename is the folder title
    // verbatim (Sanitize only replaces invalid characters). A 0755 directory
    // therefore lists what the user keeps — their banks, their employer — to
    // every other local account.
    var priv = Path.Combine(root, "perms", "Folders");
    var privStore = new VaultStore(priv);
    var made = privStore.CreateFolder("Barclays");

    var dirMode = File.GetUnixFileMode(priv);
    Check("the vault directory is owner-only",
        dirMode == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
        dirMode.ToString());
    Check("no group or other access on the directory",
        (dirMode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0,
        dirMode.ToString());

    Check("the vault file is still 0600",
        File.GetUnixFileMode(made) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
        File.GetUnixFileMode(made).ToString());

    // The title really is the filename, which is why the above matters.
    Check("the folder title is the file name", Path.GetFileName(made) == "Barclays.swv",
        Path.GetFileName(made));

    // An install created before directories were made private must repair
    // itself, or the fix only ever helps people who had no data yet.
    var legacy = Path.Combine(root, "legacy", "Folders");
    Directory.CreateDirectory(legacy);
    File.SetUnixFileMode(legacy, UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    File.WriteAllText(Path.Combine(legacy, "Barclays" + VaultStore.Extension), "{}");
    Check("the legacy directory starts world-readable",
        (File.GetUnixFileMode(legacy) & UnixFileMode.OtherRead) != 0);

    _ = new VaultStore(legacy);
    Check("opening it tightens the directory",
        File.GetUnixFileMode(legacy)
            == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
        File.GetUnixFileMode(legacy).ToString());

    // But a directory the user pointed us at that holds their own files is
    // theirs. Silently making someone's Documents folder private would be a
    // far worse surprise than the leak it prevents.
    var shared = Path.Combine(root, "their-documents");
    Directory.CreateDirectory(shared);
    File.SetUnixFileMode(shared, UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    File.WriteAllText(Path.Combine(shared, "tax return.pdf"), "not ours");
    File.WriteAllText(Path.Combine(shared, "Vault" + VaultStore.Extension), "{}");

    var before = File.GetUnixFileMode(shared);
    _ = new VaultStore(shared);
    Check("a directory holding the user's own files is left alone",
        File.GetUnixFileMode(shared) == before, File.GetUnixFileMode(shared).ToString());

    // A subdirectory is likewise not something this app put there.
    var withSubdir = Path.Combine(root, "has-subdir");
    Directory.CreateDirectory(Path.Combine(withSubdir, "something"));
    File.SetUnixFileMode(withSubdir, UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    var subBefore = File.GetUnixFileMode(withSubdir);
    _ = new VaultStore(withSubdir);
    Check("a directory containing subdirectories is left alone",
        File.GetUnixFileMode(withSubdir) == subBefore);

    // An empty directory is ours by construction.
    var empty = Path.Combine(root, "empty-vaults");
    Directory.CreateDirectory(empty);
    File.SetUnixFileMode(empty, UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    _ = new VaultStore(empty);
    Check("an empty vault directory is tightened",
        (File.GetUnixFileMode(empty) & UnixFileMode.OtherRead) == 0);

    // A relocation destination must be created the same way.
    var moved = Path.Combine(root, "perms-moved", "Folders");
    var movePlan = StorageRelocator.Plan(priv, moved);
    Check("relocating there validates", StorageRelocator.Validate(movePlan, moved, null) is null);
    Check("and moves cleanly", StorageRelocator.Move(movePlan, priv, moved) is null);
    Check("the new directory is owner-only too",
        File.GetUnixFileMode(moved) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
        File.GetUnixFileMode(moved).ToString());
}

// ---- A configured directory that is not there ----
{
    var absent = Path.Combine(root, "unplugged-drive", "Folders");

    // The whole point: do not manufacture it. Creating an empty directory at an
    // absent mountpoint both hides the problem and can block the real mount.
    var configured = new VaultStore(absent, createIfMissing: false);
    Check("a configured missing directory is not created", !Directory.Exists(absent));
    Check("and reports itself as missing", !configured.RootExists);
    Check("listing it is empty rather than throwing", configured.ListFolders().Count == 0);

    // The default location is the opposite case: absent on first run, and
    // creating it is correct.
    var firstRun = Path.Combine(root, "first-run", "Folders");
    var created = new VaultStore(firstRun);
    Check("a default missing directory IS created", Directory.Exists(firstRun));
    Check("and reports itself as present", created.RootExists);

    // Once the drive comes back, the same path works normally.
    Directory.CreateDirectory(absent);
    var reconnected = new VaultStore(absent, createIfMissing: false);
    Check("a reconnected directory reports as present", reconnected.RootExists);
    reconnected.CreateFolder("Back again");
    Check("and can be written to", reconnected.ListFolders().Count == 1);
}

// ---- Path primitives ----
{
    Check("a trailing separator does not change identity",
        AppPaths.SamePath("/a/b", "/a/b/"));
    Check("different paths are not equal", !AppPaths.SamePath("/a/b", "/a/c"));
    Check("a child is under its parent", AppPaths.IsUnder("/a/b/c", "/a/b"));
    Check("a parent with a trailing separator still contains its child",
        AppPaths.IsUnder("/a/b/c", "/a/b/"));
    Check("a directory is not under itself", !AppPaths.IsUnder("/a/b", "/a/b"));
    // "/opt/sowrite-old" must not count as living inside "/opt/sowrite".
    Check("a sibling with a shared prefix is not inside",
        !AppPaths.IsUnder("/opt/sowrite-old/x", "/opt/sowrite"));
}

Directory.Delete(root, true);
Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
