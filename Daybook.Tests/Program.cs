using Avalonia;
using System.Text.Json;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.Text;
using Daybook.ViewModels;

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
    const string ctx = "doc:aaa";

    var key = SecretKey.Create("correct horse", fast);
    var box = VaultCrypto.Encrypt(key, "attack at dawn", ctx, "hint text");
    Check("encrypt/decrypt round trip", VaultCrypto.Decrypt(key, box, ctx) == "attack at dawn");
    Check("hint preserved", box.Hint == "hint text");

    Check("right password opens",
        VaultCrypto.TryOpen(box, "correct horse", ctx, out _, out var pt) && pt == "attack at dawn");
    Check("wrong password rejected", !VaultCrypto.TryOpen(box, "wrong horse", ctx, out _, out _));

    // Tamper with one ciphertext byte: GCM must reject it.
    var raw = Convert.FromBase64String(box.Data);
    raw[0] ^= 0xFF;
    var tampered = new ProtectedBox
    {
        Version = box.Version, Kdf = box.Kdf, Salt = box.Salt, Nonce = box.Nonce,
        Data = Convert.ToBase64String(raw),
    };
    Check("tampering detected", !VaultCrypto.TryOpen(tampered, "correct horse", ctx, out _, out _));

    // Nonce must differ per encryption, or AES-GCM breaks catastrophically.
    var a = VaultCrypto.Encrypt(key, "same text", ctx);
    var b = VaultCrypto.Encrypt(key, "same text", ctx);
    Check("fresh nonce per encryption", a.Nonce != b.Nonce && a.Data != b.Data);
}

// ---- 1b. A box is bound to what it protects ----
//
// GCM authenticates the bytes it encrypts and nothing else. Without associated
// data every blob sealed under one key was interchangeable with every other, so
// anyone who could write to the file could move a document's ciphertext onto a
// different document, roll one back to an older copy, or rewrite the hint shown
// on the unlock prompt. None of that needs the password.
{
    var key = SecretKey.Create("one password", fast);

    var bank = VaultCrypto.Encrypt(key, "bank: hunter2", BoxContext.Document("doc-bank"));
    var notes = VaultCrypto.Encrypt(key, "nothing secret", BoxContext.Document("doc-notes"));

    // The premise: both open normally, under the same password.
    Check("each box opens as itself",
        VaultCrypto.TryOpen(bank, "one password", BoxContext.Document("doc-bank"), out _, out var ownText)
        && ownText == "bank: hunter2");

    // The attack: put one document's ciphertext where the other's belongs.
    Check("a box moved onto another document is refused",
        !VaultCrypto.TryOpen(notes, "one password", BoxContext.Document("doc-bank"), out _, out _));
    Check("and the swap is refused in the other direction too",
        !VaultCrypto.TryOpen(bank, "one password", BoxContext.Document("doc-notes"), out _, out _));

    // A document's box must not open as a tab's, even for the same id.
    var asTab = VaultCrypto.Encrypt(key, "tab contents", BoxContext.Tab("same-id"));
    Check("a tab's box is not a document's",
        !VaultCrypto.TryOpen(asTab, "one password", BoxContext.Document("same-id"), out _, out _));

    // A folder's payload cannot be moved between vault files.
    var vaultA = VaultCrypto.Encrypt(key, "folder A", BoxContext.Vault("file-a", 3));
    Check("a folder payload is refused by another file",
        !VaultCrypto.TryOpen(vaultA, "one password", BoxContext.Vault("file-b", 3), out _, out _));

    // The save counter is bound in too, so an older copy of a file cannot be
    // relabelled as a newer one — the whole basis of rollback detection.
    Check("a payload cannot be relabelled with a different save counter",
        !VaultCrypto.TryOpen(vaultA, "one password", BoxContext.Vault("file-a", 4), out _, out _));
    Check("but opens at the counter it was written with",
        VaultCrypto.TryOpen(vaultA, "one password", BoxContext.Vault("file-a", 3), out _, out _));

    // The envelope is covered as well: the hint is shown on the unlock prompt
    // and was previously free for anyone to rewrite.
    var reworded = new ProtectedBox
    {
        Version = bank.Version, Kdf = bank.Kdf, Salt = bank.Salt, Nonce = bank.Nonce,
        Data = bank.Data, Hint = "reminder: it is your email password",
    };
    Check("rewriting the hint invalidates the box",
        !VaultCrypto.TryOpen(reworded, "one password", BoxContext.Document("doc-bank"), out _, out _));

    // And the KDF cost, which decides how expensive guessing is. This one holds
    // twice over: altering the cost also changes the key the password derives
    // to, so it would fail even unbound. Kept as a statement of the property,
    // not as evidence that the binding works — the checks above are that.
    var cheapened = new ProtectedBox
    {
        Version = bank.Version,
        Kdf = new KdfParams { MemoryKib = 8, Iterations = 1, Parallelism = 1 },
        Salt = bank.Salt, Nonce = bank.Nonce, Data = bank.Data, Hint = bank.Hint,
    };
    Check("rewriting the KDF cost invalidates the box",
        !VaultCrypto.TryOpen(cheapened, "one password", BoxContext.Document("doc-bank"), out _, out _));

    // Stripping the version marker must not strip the binding with it. The
    // marker is unauthenticated, so this is the obvious thing to try.
    var downgraded = new ProtectedBox
    {
        Version = 0, Kdf = bank.Kdf, Salt = bank.Salt, Nonce = bank.Nonce,
        Data = bank.Data, Hint = bank.Hint,
    };
    Check("a bound box cannot be downgraded to an unbound one",
        !VaultCrypto.TryOpen(downgraded, "one password", BoxContext.Document("doc-bank"), out _, out _));

    Check("a new box records the current format", bank.Version == ProtectedBox.CurrentVersion,
        $"{bank.Version}");
}

// ---- 1c. Files written before the binding existed still open ----
//
// The compatibility case that matters most, because the files it describes are
// the ones already on the user's disk. A box from before this change carries no
// version marker and no associated data, and must keep opening exactly as it
// did — then be upgraded silently the next time it is written.
//
// The legacy box is built the way the old code built it, with no associated
// data at all, rather than by trusting the current code to reproduce it.
{
    var key = SecretKey.Create("old password", fast);

    var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
    var plain = System.Text.Encoding.UTF8.GetBytes("secrets from before");
    var cipher = new byte[plain.Length];
    var tag = new byte[16];
    using (var aes = new System.Security.Cryptography.AesGcm(key.Key, 16))
        aes.Encrypt(nonce, plain, cipher, tag);

    var blob = new byte[cipher.Length + 16];
    cipher.CopyTo(blob, 0);
    tag.CopyTo(blob, cipher.Length);

    var legacy = new ProtectedBox
    {
        // No Version: absent in the JSON, and so zero here.
        Kdf = key.Kdf.Clone(),
        Salt = Convert.ToBase64String(key.Salt),
        Nonce = Convert.ToBase64String(nonce),
        Data = Convert.ToBase64String(blob),
        Hint = "old hint",
    };

    Check("an unbound box is recognised by its missing version", legacy.Version == 0);
    Check("an old box still opens with its password",
        VaultCrypto.TryOpen(legacy, "old password", BoxContext.Document("doc-old"),
            out var reopenedKey, out var old)
        && old == "secrets from before",
        old);
    Check("and still refuses the wrong password",
        !VaultCrypto.TryOpen(legacy, "not it", BoxContext.Document("doc-old"), out _, out _));

    // The context is ignored for an unbound box, which is precisely the
    // weakness being fixed: until it is rewritten it can still be moved.
    Check("an unbound box is not yet bound to anything",
        VaultCrypto.TryOpen(legacy, "old password", BoxContext.Document("somewhere-else"),
            out _, out _));

    // Saving it again upgrades it, and from then on it is bound.
    var upgraded = VaultCrypto.Encrypt(
        reopenedKey!, "secrets from before", BoxContext.Document("doc-old"), "old hint");
    Check("rewriting an old box upgrades the format",
        upgraded.Version == ProtectedBox.CurrentVersion, $"{upgraded.Version}");
    Check("and the upgraded box is bound to its document",
        !VaultCrypto.TryOpen(upgraded, "old password", BoxContext.Document("somewhere-else"),
            out _, out _));
    Check("while still opening in the right place",
        VaultCrypto.TryOpen(upgraded, "old password", BoxContext.Document("doc-old"), out _, out var back)
        && back == "secrets from before");
}

// ---- 1d. Damage is reported as damage, not as a wrong password ----
//
// These used to escape the unlock dialog as raw FormatException and
// ArgumentException, which surfaced as a crash. Reporting them as "incorrect
// password" would be no better: no password opens a truncated file, and the one
// the user is about to doubt is very likely correct.
{
    var key = SecretKey.Create("a password", fast);
    var ctx = BoxContext.Document("doc-x");
    var good = VaultCrypto.Encrypt(key, "contents", ctx);

    ProtectedBox Broken(Action<ProtectedBox> break_)
    {
        var box = new ProtectedBox
        {
            Version = good.Version, Kdf = good.Kdf.Clone(), Salt = good.Salt,
            Nonce = good.Nonce, Data = good.Data, Hint = good.Hint,
        };
        break_(box);
        return box;
    }

    bool Damaged(ProtectedBox box)
    {
        try
        {
            VaultCrypto.TryOpen(box, "a password", ctx, out _, out _);
            return false;
        }
        catch (CorruptVaultException)
        {
            return true;
        }
    }

    Check("ciphertext that is not base64 reads as damage",
        Damaged(Broken(b => b.Data = "not base64 !!")));
    Check("a nonce that is not base64 reads as damage",
        Damaged(Broken(b => b.Nonce = "@@@@")));
    Check("a salt that is not base64 reads as damage",
        Damaged(Broken(b => b.Salt = "%%%%")));
    Check("a nonce of the wrong length reads as damage",
        Damaged(Broken(b => b.Nonce = Convert.ToBase64String(new byte[7]))));
    Check("a blob too short to hold a tag reads as damage",
        Damaged(Broken(b => b.Data = Convert.ToBase64String(new byte[4]))));
    Check("unusable KDF settings read as damage",
        Damaged(Broken(b => b.Kdf = new KdfParams { MemoryKib = 0, Iterations = 0, Parallelism = 0 })));

    // The line that must not move: a failed tag check stays a wrong password,
    // because tampering and a typo genuinely cannot be told apart and guessing
    // would leak which files an attacker had touched.
    var flipped = Convert.FromBase64String(good.Data);
    flipped[0] ^= 0xFF;
    var tamperedBox = Broken(b => b.Data = Convert.ToBase64String(flipped));
    Check("a failed tag check is still reported as a wrong password",
        !Damaged(tamperedBox)
        && !VaultCrypto.TryOpen(tamperedBox, "a password", ctx, out _, out _));
    Check("and an actually wrong password is not reported as damage",
        !Damaged(good) && !VaultCrypto.TryOpen(good, "wrong", ctx, out _, out _));
    Check("while the intact box still opens",
        VaultCrypto.TryOpen(good, "a password", ctx, out _, out var fine) && fine == "contents");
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

    // The two insert buttons differ only in whether the clipboard is asked for,
    // so a caller that ignored the flag would still look like it worked.
    var dialog = new Daybook.ViewModels.Dialogs.PasswordGeneratorViewModel();
    dialog.InsertCommand.Execute(null);
    Check("Insert hands back the password without asking for the clipboard",
        dialog.Completion.Result is Daybook.ViewModels.Dialogs.PasswordGeneratorResult
            { Copy: false } plain && plain.Password == dialog.Generated);

    var both = new Daybook.ViewModels.Dialogs.PasswordGeneratorViewModel();
    both.CopyAndInsertCommand.Execute(null);
    Check("Copy + Insert asks for it",
        both.Completion.Result is Daybook.ViewModels.Dialogs.PasswordGeneratorResult
            { Copy: true } copied && copied.Password == both.Generated);
}

// ---- 3. Vault store: unprotected folder ----
var root = Path.Combine(Path.GetTempPath(), "daybook-test-" + Guid.NewGuid().ToString("n"));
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

    // The document exists before its box does: the box is bound to the
    // document's id, so there is nothing to encrypt against until it has one.
    var lockedDoc = new DocumentData { Title = "Locked doc", Content = null };
    var docKey = SecretKey.Create("doc-pass", fast);
    lockedDoc.Protection = VaultCrypto.Encrypt(
        docKey, "inner secret", BoxContext.Document(lockedDoc.Id));
    payload.Tabs[0].Documents!.Add(lockedDoc);

    var folderKey = SecretKey.Create("outer-pass", fast);
    store.ApplyPayload(file, payload, folderKey);
    store.Save(path, file);

    Check("inner secret absent from disk", !File.ReadAllText(path).Contains("inner secret"));

    store.TryOpenProtected(store.ReadFile(path), "outer-pass", out _, out var p3);
    var doc = p3!.Tabs[0].Documents![0];
    Check("doc title visible after folder unlock", doc.Title == "Locked doc");
    Check("doc body still encrypted", doc.Content is null && doc.Protection is not null);
    Check("doc opens with its own password",
        VaultCrypto.TryOpen(doc.Protection!, "doc-pass", BoxContext.Document(doc.Id), out _, out var inner)
        && inner == "inner secret");
    Check("doc rejects folder password",
        !VaultCrypto.TryOpen(doc.Protection!, "outer-pass", BoxContext.Document(doc.Id), out _, out _));
}

// ---- 6. Protected tab hides document titles ----
{
    var path = store.CreateFolder("TabLock");
    var file = store.ReadFile(path);
    var payload = store.OpenUnprotected(file);

    var docs = new List<DocumentData> { new() { Title = "Very Secret Title", Content = "body" } };
    var tabKey = SecretKey.Create("tab-pass", fast);
    payload.Tabs[0].Protection = VaultCrypto.Encrypt(
        tabKey, JsonSerializer.Serialize(docs), BoxContext.Tab(payload.Tabs[0].Id));
    payload.Tabs[0].Documents = null;

    store.ApplyPayload(file, payload, null);
    store.Save(path, file);

    Check("tab hides doc titles on disk", !File.ReadAllText(path).Contains("Very Secret Title"));

    var reopened = store.OpenUnprotected(store.ReadFile(path));
    Check("tab name still visible", reopened.Tabs[0].Title == "Main");
    Check("tab contents encrypted", reopened.Tabs[0].Documents is null);
    Check("tab opens with its password",
        VaultCrypto.TryOpen(reopened.Tabs[0].Protection!, "tab-pass",
            BoxContext.Tab(reopened.Tabs[0].Id), out _, out var tabJson)
        && JsonSerializer.Deserialize<List<DocumentData>>(tabJson!)![0].Title == "Very Secret Title");
}

// ---- 6b. A document written before scroll anchors existed still opens ----
//
// The reading position used to be a pixel offset and is now the character at
// the top of the viewport. Files on disk predate the change, and there is no
// version bump to catch them: the old field is simply absent from new writes
// and the new field absent from old reads. Absent has to be distinguishable
// from zero, or every old document would claim to have been left at the very
// top — hence the nullable, and hence this check.
{
    const string legacy =
        """{"id":"d1","title":"Old","content":"body","caret":42,"scroll":1234.5}""";

    var old = JsonSerializer.Deserialize<DocumentData>(legacy)!;
    Check("an old document has no anchor", old.ScrollAnchor is null, $"{old.ScrollAnchor}");
    Check("and keeps its pixel offset to fall back on", Math.Abs(old.Scroll - 1234.5) < 0.01,
        $"{old.Scroll}");
    Check("and its caret is unaffected", old.Caret == 42, $"{old.Caret}");

    // Zero is a real anchor — the top of the document — and must not read as
    // "no anchor recorded", which would send the fallback to the old pixel
    // value instead of to the top.
    var atTop = JsonSerializer.Deserialize<DocumentData>(
        """{"id":"d2","title":"Top","content":"body","scroll":900,"scrollAnchor":0}""")!;
    Check("an anchor of zero is a position, not a missing one",
        atTop.ScrollAnchor == 0, $"{atTop.ScrollAnchor?.ToString() ?? "null"}");

    // A new write carries the anchor back out.
    var written = JsonSerializer.Serialize(new DocumentData { Title = "New", ScrollAnchor = 77 });
    Check("a new document writes its anchor", written.Contains("\"scrollAnchor\":77"), written);
}

// ---- 6c. A whole vault file from before the binding opens and upgrades ----
//
// The unit test above proves the box migrates. This proves the file does: an
// on-disk vault with no "id" at all, whose folder payload was sealed without
// associated data. Both have to survive, because this describes every file the
// user already has.
{
    var legacyKey = SecretKey.Create("folder-pass", fast);
    var payloadJson = JsonSerializer.Serialize(new FolderPayload
    {
        Tabs = { new TabData { Title = "Main" } },
    });

    var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
    var plain = System.Text.Encoding.UTF8.GetBytes(payloadJson);
    var cipher = new byte[plain.Length];
    var tag = new byte[16];
    using (var aes = new System.Security.Cryptography.AesGcm(legacyKey.Key, 16))
        aes.Encrypt(nonce, plain, cipher, tag);      // no associated data

    var blob = new byte[cipher.Length + 16];
    cipher.CopyTo(blob, 0);
    tag.CopyTo(blob, cipher.Length);

    var legacyBox = new ProtectedBox
    {
        Kdf = legacyKey.Kdf.Clone(),
        Salt = Convert.ToBase64String(legacyKey.Salt),
        Nonce = Convert.ToBase64String(nonce),
        Data = Convert.ToBase64String(blob),
    };

    // Written by hand with no "id" key, which is the shape of an older file —
    // serializing a VaultFile would supply one from its initializer and the
    // test would never exercise the backfill.
    var legacyPath = Path.Combine(store.RootDirectory, "Legacy" + VaultStore.Extension);
    File.WriteAllText(legacyPath,
        "{\"v\":1,\"title\":\"Legacy\",\"modified\":\"2026-01-01T00:00:00Z\",\"protection\":"
        + JsonSerializer.Serialize(legacyBox) + "}");

    Check("the old file really has no id", !File.ReadAllText(legacyPath).Contains("\"id\""));

    var reread = store.ReadFile(legacyPath);
    Check("reading one assigns an id", !string.IsNullOrWhiteSpace(reread.Id));
    Check("an old protected folder still opens",
        store.TryOpenProtected(reread, "folder-pass", out var openedKey, out var openedPayload)
        && openedPayload!.Tabs[0].Title == "Main");
    Check("and still refuses a wrong password",
        !store.TryOpenProtected(store.ReadFile(legacyPath), "nope", out _, out _));

    // Save it back: the id is persisted and the payload is rebound to it.
    store.ApplyPayload(reread, openedPayload!, openedKey);
    store.Save(legacyPath, reread);

    var after = store.ReadFile(legacyPath);
    Check("the id is persisted by the save", after.Id == reread.Id, after.Id);
    Check("the payload was upgraded to the bound format",
        after.Protection!.Version == ProtectedBox.CurrentVersion,
        $"{after.Protection!.Version}");
    Check("and it still opens with the same password",
        store.TryOpenProtected(after, "folder-pass", out _, out var afterPayload)
        && afterPayload!.Tabs[0].Title == "Main");

    // Now bound: the same ciphertext moved into a different file is refused.
    var impostor = store.ReadFile(legacyPath);
    impostor.Id = Guid.NewGuid().ToString("n");
    Check("the upgraded payload cannot be moved to another file",
        !store.TryOpenProtected(impostor, "folder-pass", out _, out _));
}

// ---- 6c-2. A vault sealed after the binding but before the counter ----
//
// The regression that locked a real folder out. Boxes were first bound to
// "vault:{id}"; the save counter was then folded into that string, making it
// "vault:{id}:{n}" — but the box version stayed at 1, so nothing marked which of
// the two a given file had been sealed under. Every folder saved in that window
// was looked up under an identity it was never sealed with, and a changed
// identity fails the tag check exactly as a wrong password does. The user was
// told their password was incorrect, on a correct password and intact data.
//
// The shape matters, and this is the shape that bites: version 1, and a file
// with no counter of its own. Written through the store's own reader and opened
// through TryOpenProtected, because the bug lived in the identity the caller
// hands down, not in VaultCrypto — a test that called Decrypt with a
// hand-picked context would pass while the app stayed locked out.
{
    var oldKey = SecretKey.Create("counter-pass", fast);
    var fileId = Guid.NewGuid().ToString("n");
    var payloadJson = JsonSerializer.Serialize(new FolderPayload
    {
        Tabs = { new TabData { Title = "Notes" } },
    });

    // Sealed by hand under the era's own recipe — the "sowrite-box-v1" domain
    // separator and the counter-less context — rather than by asking the current
    // code to reproduce it. That is the point of the test: if production ever
    // stops being able to rebuild this exact associated data, this has to fail,
    // and it cannot do that if it is built from the same code it is checking.
    var oldNonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
    var oldBox = new ProtectedBox
    {
        Version = ProtectedBox.UncountedVersion,
        Kdf = oldKey.Kdf.Clone(),
        Salt = Convert.ToBase64String(oldKey.Salt),
        Nonce = Convert.ToBase64String(oldNonce),
        Hint = "before the counter",
    };

    static byte[] LegacyAad(string domain, string context, ProtectedBox box)
    {
        var sb = new System.Text.StringBuilder();
        void Append(string f) => sb.Append(f.Length).Append(':').Append(f).Append(';');
        Append(domain);
        Append(context);
        Append(box.Kdf.MemoryKib.ToString());
        Append(box.Kdf.Iterations.ToString());
        Append(box.Kdf.Parallelism.ToString());
        Append(box.Salt);
        Append(box.Nonce);
        Append(box.Hint ?? "");
        return System.Text.Encoding.UTF8.GetBytes(sb.ToString());
    }

    {
        var plain = System.Text.Encoding.UTF8.GetBytes(payloadJson);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new System.Security.Cryptography.AesGcm(oldKey.Key, 16);
        aes.Encrypt(oldNonce, plain, cipher, tag,
            LegacyAad("sowrite-box-v1", "vault:" + fileId, oldBox));

        var blob = new byte[cipher.Length + 16];
        cipher.CopyTo(blob, 0);
        tag.CopyTo(blob, cipher.Length);
        oldBox.Data = Convert.ToBase64String(blob);
    }

    var countlessPath = Path.Combine(store.RootDirectory, "Countless" + VaultStore.Extension);
    File.WriteAllText(countlessPath,
        $"{{\"v\":1,\"id\":\"{fileId}\",\"title\":\"Countless\","
        + "\"modified\":\"2026-01-01T00:00:00Z\",\"protection\":"
        + JsonSerializer.Serialize(oldBox) + "}");

    // The absent counter is the whole point: present it would read back as the
    // number it was sealed with and nothing would have broken.
    Check("the file really has no save counter", !File.ReadAllText(countlessPath).Contains("\"n\""));

    var countless = store.ReadFile(countlessPath);
    Check("it reads back at counter zero", countless.SaveCounter == 0, $"{countless.SaveCounter}");
    Check("a folder sealed before the counter still opens",
        store.TryOpenProtected(countless, "counter-pass", out var countlessKey, out var countlessPayload)
        && countlessPayload!.Tabs[0].Title == "Notes");
    Check("and a wrong password is still refused",
        !store.TryOpenProtected(store.ReadFile(countlessPath), "nope", out _, out _));

    // Saving upgrades it to the counted format, and the old identity stops
    // applying — the compatibility path is for reading, never for writing.
    store.ApplyPayload(countless, countlessPayload!, countlessKey);
    store.Save(countlessPath, countless);

    var upgradedFile = store.ReadFile(countlessPath);
    Check("saving upgrades it past the uncounted format",
        upgradedFile.Protection!.Version == ProtectedBox.CurrentVersion,
        $"{upgradedFile.Protection!.Version}");
    Check("the save counter is now recorded", upgradedFile.SaveCounter == 1,
        $"{upgradedFile.SaveCounter}");
    Check("and it opens under the counted identity",
        store.TryOpenProtected(upgradedFile, "counter-pass", out _, out var upgradedPayload)
        && upgradedPayload!.Tabs[0].Title == "Notes");

    // Rewriting the marker down to 1 does not shed the counter. One of the three
    // recipes tried for a version-1 box is the current one, so the box still
    // opens — but it opens under an identity that has the counter in it, which
    // is the property that matters. Moving the number does not weaken anything;
    // only a matching tag does.
    var downgraded = store.ReadFile(countlessPath);
    downgraded.Protection!.Version = ProtectedBox.UncountedVersion;
    downgraded.SaveCounter = 0;
    Check("rewriting the marker down does not let the counter be rewound",
        !store.TryOpenProtected(downgraded, "counter-pass", out _, out _));

    // And the counter is genuinely bound once the file is at the new format.
    var rewound = store.ReadFile(countlessPath);
    rewound.SaveCounter = 0;
    Check("an upgraded file is bound to its counter",
        !store.TryOpenProtected(rewound, "counter-pass", out _, out _));

    // The middle era: the counter had joined the identity but the rename had not
    // yet rewritten the domain separator. Also marked version 1, and it has to
    // open too — a folder last saved in that window is just as locked out.
    var midKey = SecretKey.Create("middle-pass", fast);
    var midId = Guid.NewGuid().ToString("n");
    var midNonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
    var midBox = new ProtectedBox
    {
        Version = ProtectedBox.UncountedVersion,
        Kdf = midKey.Kdf.Clone(),
        Salt = Convert.ToBase64String(midKey.Salt),
        Nonce = Convert.ToBase64String(midNonce),
    };
    {
        var plain = System.Text.Encoding.UTF8.GetBytes(payloadJson);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new System.Security.Cryptography.AesGcm(midKey.Key, 16);
        aes.Encrypt(midNonce, plain, cipher, tag,
            LegacyAad("sowrite-box-v1", $"vault:{midId}:7", midBox));

        var blob = new byte[cipher.Length + 16];
        cipher.CopyTo(blob, 0);
        tag.CopyTo(blob, cipher.Length);
        midBox.Data = Convert.ToBase64String(blob);
    }

    var midPath = Path.Combine(store.RootDirectory, "Middle" + VaultStore.Extension);
    File.WriteAllText(midPath,
        $"{{\"v\":1,\"id\":\"{midId}\",\"n\":7,\"title\":\"Middle\","
        + "\"modified\":\"2026-01-01T00:00:00Z\",\"protection\":"
        + JsonSerializer.Serialize(midBox) + "}");

    var mid = store.ReadFile(midPath);
    Check("it kept its counter", mid.SaveCounter == 7, $"{mid.SaveCounter}");
    Check("a folder sealed under the old domain separator still opens",
        store.TryOpenProtected(mid, "middle-pass", out _, out var midPayload)
        && midPayload!.Tabs[0].Title == "Notes");
    Check("and a wrong password is still refused there",
        !store.TryOpenProtected(store.ReadFile(midPath), "nope", out _, out _));

    // Its counter is bound, unlike the uncounted era's.
    var midRewound = store.ReadFile(midPath);
    midRewound.SaveCounter = 6;
    Check("the old-domain box is still bound to its counter",
        !store.TryOpenProtected(midRewound, "middle-pass", out _, out _));
}

// ---- 6d. A file that has gone backwards is noticed ----
//
// An older copy of a vault is valid: same key, opens cleanly, nothing inside it
// says it is stale. The only thing that gives it away is being behind the
// highest counter this installation has recorded, which is kept with the
// preferences rather than in the vault directory.
{
    var settings = new AppSettings();
    var path = store.CreateFolder("Rollback");

    // CreateFolder writes once, so the counter starts at one rather than zero.
    var first = store.ReadFile(path);
    Check("creating a folder counts as a save", first.SaveCounter == 1, $"{first.SaveCounter}");

    // A file never seen before has nothing to be behind. Warning here would
    // fire on every folder the first time it is opened, which is how a warning
    // gets trained away.
    Check("a file seen for the first time is not suspicious",
        !RollbackGuard.LooksRolledBack(settings, first, out _));

    Check("and recording it stores the mark", RollbackGuard.Record(settings, first));
    Check("recording the same thing twice changes nothing",
        !RollbackGuard.Record(settings, first));

    // Keep a copy of the file as it stands, then move it on.
    var oldBytes = File.ReadAllBytes(path);

    var payload = store.OpenUnprotected(first);
    payload.Tabs[0].Title = "Renamed tab";
    store.ApplyPayload(first, payload, null);
    store.Save(path, first);
    store.ApplyPayload(first, payload, null);
    store.Save(path, first);

    var current = store.ReadFile(path);
    Check("rewriting the contents advances the counter",
        current.SaveCounter == 3, $"{current.SaveCounter}");
    RollbackGuard.Record(settings, current);

    // A rename rewrites the file but not its contents, so it must not count —
    // it re-encrypts nothing, and bumping here would invalidate the binding.
    store.RenameFolder(path, "Rollback renamed");
    var renamed = store.ReadFile(path);
    Check("renaming a folder does not advance the counter",
        renamed.SaveCounter == 3, $"{renamed.SaveCounter}");
    Check("and a rename is not mistaken for a rollback",
        !RollbackGuard.LooksRolledBack(settings, renamed, out _));

    // The attack, or the accident: put the older file back.
    File.WriteAllBytes(path, oldBytes);
    var restored = store.ReadFile(path);

    Check("the restored copy is genuinely older",
        restored.SaveCounter == 1, $"{restored.SaveCounter}");
    Check("and it opens perfectly well, which is the problem",
        store.OpenUnprotected(restored).Tabs.Count == 1);
    Check("a rolled-back file is noticed",
        RollbackGuard.LooksRolledBack(settings, restored, out var expected) && expected == 3,
        $"expected {expected}");

    // Opening it must not quietly erase the evidence.
    Check("merely recording a rolled-back file does not lower the mark",
        !RollbackGuard.Record(settings, restored));
    Check("so it is still noticed the next time",
        RollbackGuard.LooksRolledBack(settings, restored, out _));

    // Accepting it is the user saying "yes, I restored that on purpose".
    RollbackGuard.Accept(settings, restored);
    Check("accepting it settles the mark", !RollbackGuard.LooksRolledBack(settings, restored, out _));

    // A deleted file's mark is dropped, driven by the delete itself. Pruning
    // against whatever is on disk instead would be a trap: the listing skips
    // unreadable files and returns nothing when the directory is missing, so an
    // unplugged drive would throw away every mark — and a discarded mark reads
    // as a first sighting, which never warns.
    var deletedId = restored.Id;
    string? announced = null;
    void NoteDelete(string id) => announced = id;

    VaultFileIo.Deleted += NoteDelete;
    try
    {
        store.DeleteFolder(path);
    }
    finally
    {
        VaultFileIo.Deleted -= NoteDelete;
    }

    Check("deleting a folder announces which file it was", announced == deletedId,
        $"{announced} vs {deletedId}");
    Check("and its mark can then be forgotten",
        RollbackGuard.Forget(settings, deletedId));
    Check("so nothing is left behind for it",
        !settings.VaultCounters.ContainsKey(deletedId));
    Check("forgetting an id that was never there is harmless",
        !RollbackGuard.Forget(settings, "never-existed"));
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
        && svc.Current.IdleLockMinutes == 10);
    Check("default idle timeout is 10 minutes", svc.IdleTimeout == TimeSpan.FromMinutes(10));

    svc.Current.Theme = "Sepia";
    svc.Current.IdleLockMinutes = 3;
    svc.Current.Window = new WindowPlacement
        { X = -1280, Y = 40, Width = 1000, Height = 720, IsMaximized = false, IsValid = true };
    svc.Save();

    Check("settings file written", File.Exists(cfg));
    Check("settings file has no BOM", File.ReadAllBytes(cfg)[0] != 0xEF);

    var reloaded = new SettingsService(cfg);
    Check("theme round trips", reloaded.Current.Theme == "Sepia", reloaded.Current.Theme);
    Check("idle minutes round trip", reloaded.Current.IdleLockMinutes == 3);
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

    // A theme saved before backgrounds were per screen: one shared mode and
    // fit, and an image for each list. It has to come up looking exactly as it
    // did — each list with its own image, and an open tracker or alarm painted
    // as its list, which is what those two screens did then.
    var scenic = new CustomTheme
    {
        Name = "Scenic",
        Background = "#101014",
        BackgroundMode = "gradient",
        GradientTo = "#402060",
        GradientDirection = "diagonalUp",
        BackgroundImage = "/tmp/wall.png",
        TrackerBackgroundImage = "/tmp/trackers.png",
        AlarmBackgroundImage = "/tmp/alarms.png",
        BackgroundImageFit = "tile",
    };

    var scenicPalette = ThemePalette.FromCustom(scenic);
    Check("an older theme has no per-screen map", scenic.Backgrounds is null);
    Check("its shared mode and fit reach every screen",
        BackgroundScreens.All.All(sc =>
            scenicPalette.BackgroundFor(sc).Mode == StartupBackgroundMode.Gradient
            && scenicPalette.BackgroundFor(sc).Fit == BackgroundImageFit.Tile),
        string.Join(", ", BackgroundScreens.All.Select(sc => scenicPalette.BackgroundFor(sc))));
    Check("each list keeps its own image",
        scenicPalette.NotesBackground.Image == "/tmp/wall.png"
        && scenicPalette.TrackersBackground.Image == "/tmp/trackers.png"
        && scenicPalette.AlarmsBackground.Image == "/tmp/alarms.png");
    Check("and an open tracker or alarm starts as its list",
        scenicPalette.TrackerBackground == scenicPalette.TrackersBackground
        && scenicPalette.AlarmBackground == scenicPalette.AlarmsBackground);
    Check("its one gradient reaches every screen",
        BackgroundScreens.All.All(sc =>
            scenicPalette.BackgroundFor(sc).GradientTo == "#402060"
            && scenicPalette.BackgroundFor(sc).GradientFrom == ""
            && scenicPalette.BackgroundFor(sc).Direction == GradientDirection.DiagonalUp),
        scenicPalette.TrackerBackground.ToString());

    // A theme from before the tracker and alarm lists had images at all. Its
    // one image is the folder list's, and nothing else borrows it.
    {
        var legacyCfg = Path.Combine(root, "bg-legacy", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyCfg)!);
        File.WriteAllText(legacyCfg, """
            { "customThemes": [ { "name": "Old", "backgroundMode": "image",
                                  "backgroundImage": "/tmp/old.png" } ] }
            """);
        var legacy = new SettingsService(legacyCfg).Current.CustomThemes.FirstOrDefault();
        var legacyPalette = legacy is null ? null : ThemePalette.FromCustom(legacy);

        Check("an older theme's image stays on the folder list",
            legacyPalette?.NotesBackground.Image == "/tmp/old.png",
            legacyPalette?.NotesBackground.Image);
        Check("and no other screen has one",
            legacyPalette is not null
            && BackgroundScreens.All.Where(sc => sc != BackgroundScreen.Notes)
                .All(sc => legacyPalette.BackgroundFor(sc).Image == ""));
    }

    // Every screen different from every other — gradient included — so a
    // screen read from or written to its neighbour's slot cannot pass.
    var perScreen = ThemePalette.FromCustom(new CustomTheme { Name = "Per screen" }) with
    {
        NotesBackground = new(StartupBackgroundMode.Image, "/tmp/notes.png", BackgroundImageFit.Center,
            "#110000", "#001100", GradientDirection.Horizontal),
        TrackersBackground = new(StartupBackgroundMode.Gradient, "/tmp/trackers.png", BackgroundImageFit.Tile,
            "#220000", "#002200", GradientDirection.DiagonalDown),
        TrackerBackground = new(StartupBackgroundMode.Gradient, "/tmp/tracker.png", BackgroundImageFit.Tile,
            "", "#003300", GradientDirection.DiagonalUp),
        AlarmsBackground = new(StartupBackgroundMode.Solid, "/tmp/alarms.png", BackgroundImageFit.Center,
            "#440000", "", GradientDirection.Vertical),
        AlarmBackground = new(StartupBackgroundMode.Image, "/tmp/alarm.png", BackgroundImageFit.Stretch,
            "#550000", "#005500", GradientDirection.Horizontal),
    };
    Check("the five test backgrounds really are all different",
        BackgroundScreens.All.Select(perScreen.BackgroundFor).Distinct().Count() == 5);
    Check("and so are their gradients alone",
        BackgroundScreens.All.Select(sc => perScreen.BackgroundFor(sc))
            .Select(b => (b.GradientFrom, b.GradientTo)).Distinct().Count() == 5);

    var bgCfg = Path.Combine(root, "bg", "settings.json");
    Directory.CreateDirectory(Path.GetDirectoryName(bgCfg)!);
    var bgSvc = new SettingsService(bgCfg);
    bgSvc.Current.CustomThemes.Add(perScreen.ToCustom());
    bgSvc.Save();

    var bgBack = new SettingsService(bgCfg).Current.CustomThemes[0];
    var bgBackPalette = ThemePalette.FromCustom(bgBack);
    foreach (var sc in BackgroundScreens.All)
        Check($"the {BackgroundScreens.Describe(sc)} background survives a reload",
            bgBackPalette.BackgroundFor(sc) == perScreen.BackgroundFor(sc),
            $"{bgBackPalette.BackgroundFor(sc)} vs {perScreen.BackgroundFor(sc)}");
    Check("the whole palette survives a reload", bgBackPalette == perScreen);
    Check("each screen is stored under its own word",
        bgBack.Backgrounds is not null
        && bgBack.Backgrounds["tracker"].Image == "/tmp/tracker.png"
        && bgBack.Backgrounds["trackers"].Mode == "gradient"
        && bgBack.Backgrounds["alarms"].Fit == "center"
        && bgBack.Backgrounds["trackers"].GradientFrom == "#220000"
        && bgBack.Backgrounds["tracker"].GradientDirection == "diagonalUp",
        bgBack.Backgrounds is null ? "none" : string.Join(", ", bgBack.Backgrounds.Keys));

    // What a build from before this change reads from the same file: the
    // Notes list's mode and fit, and each list's image.
    Check("the older keys are still written for an older build",
        bgBack.BackgroundMode == "image" && bgBack.BackgroundImageFit == "center"
        && bgBack.BackgroundImage == "/tmp/notes.png"
        && bgBack.TrackerBackgroundImage == "/tmp/trackers.png"
        && bgBack.AlarmBackgroundImage == "/tmp/alarms.png"
        && bgBack.GradientTo == "#001100" && bgBack.GradientDirection == "horizontal",
        $"{bgBack.BackgroundMode} {bgBack.BackgroundImageFit} {bgBack.BackgroundImage}");

    // Once the map is there it decides, even where the older keys disagree —
    // they are only a fallback for a screen it does not mention. Nonsense in it
    // falls back to defaults like everything else in the file.
    {
        var mixedCfg = Path.Combine(root, "bg-mixed", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(mixedCfg)!);
        File.WriteAllText(mixedCfg, """
            { "customThemes": [ { "name": "Mixed", "backgroundMode": "image",
                                  "trackerBackgroundImage": "/tmp/old-trackers.png",
                                  "gradientTo": "#123456", "gradientDirection": "horizontal",
                                  "backgrounds": {
                                    "tracker": { "mode": "solid" },
                                    "alarm": { "mode": "wallpaper", "fit": "zoom" },
                                    "notes": null } } ] }
            """);
        var mixed = new SettingsService(mixedCfg).Current.CustomThemes.FirstOrDefault();
        var mixedPalette = mixed is null ? null : ThemePalette.FromCustom(mixed);

        Check("a screen in the map takes its mode from there",
            mixedPalette?.TrackerBackground.Mode == StartupBackgroundMode.Solid,
            mixedPalette?.TrackerBackground.ToString());
        Check("a screen missing from the map falls back to the older keys",
            mixedPalette?.TrackersBackground ==
                new ScreenBackground(StartupBackgroundMode.Image, "/tmp/old-trackers.png", BackgroundImageFit.Stretch,
                    "", "#123456", GradientDirection.Horizontal),
            mixedPalette?.TrackersBackground.ToString());
        // An entry written before gradients were per screen has a mode but no
        // gradient keys. It keeps the theme-wide gradient it was painted with.
        Check("a map entry without a gradient takes the theme-wide one",
            mixedPalette?.TrackerBackground.GradientTo == "#123456"
            && mixedPalette?.TrackerBackground.Direction == GradientDirection.Horizontal
            && mixedPalette?.TrackerBackground.GradientFrom == "",
            mixedPalette?.TrackerBackground.ToString());
        Check("so does one that is null in it",
            mixedPalette?.NotesBackground.Mode == StartupBackgroundMode.Image,
            mixedPalette?.NotesBackground.ToString());
        Check("an unknown mode or fit in the map reads as the default",
            mixedPalette?.AlarmBackground.Mode == StartupBackgroundMode.Solid
            && mixedPalette?.AlarmBackground.Fit == BackgroundImageFit.Stretch,
            mixedPalette?.AlarmBackground.ToString());
    }

    // A palette equality check, for the same reason as the swatch one above:
    // the settings picker matches SelectedItem by equality, so two themes that
    // differ only in one screen's background must not compare equal.
    Check("two palettes with the same backgrounds are equal",
        scenicPalette == ThemePalette.FromCustom(scenic));
    foreach (var sc in BackgroundScreens.All)
    {
        var b0 = perScreen.BackgroundFor(sc);
        Check($"a different {BackgroundScreens.Describe(sc)} mode makes two palettes unequal",
            perScreen != perScreen.WithBackground(sc, b0 with { Mode = StartupBackgroundMode.Gradient == b0.Mode ? StartupBackgroundMode.Solid : StartupBackgroundMode.Gradient }));
        Check($"so does a different {BackgroundScreens.Describe(sc)} image",
            perScreen != perScreen.WithBackground(sc, b0 with { Image = "/tmp/other.png" }));
        Check($"or a different {BackgroundScreens.Describe(sc)} gradient start",
            perScreen != perScreen.WithBackground(sc, b0 with { GradientFrom = "#ABCDEF" }));
        Check($"or end",
            perScreen != perScreen.WithBackground(sc, b0 with { GradientTo = "#ABCDEF" }));
        Check($"and WithBackground changes only the {BackgroundScreens.Describe(sc)}",
            BackgroundScreens.All.Where(o => o != sc).All(o =>
                perScreen.WithBackground(sc, ScreenBackground.Solid).BackgroundFor(o) == perScreen.BackgroundFor(o))
            && perScreen.WithBackground(sc, ScreenBackground.Solid).BackgroundFor(sc) == ScreenBackground.Solid);
    }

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
    // combining that with "Daybook/Folders" yields a relative path — which puts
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
    Environment.SetEnvironmentVariable("DAYBOOK_TEST_DIR", "/srv/vaults");
    Check("$VAR expands", AppPaths.Expand("$DAYBOOK_TEST_DIR/a") == "/srv/vaults/a");
    Check("${VAR} expands", AppPaths.Expand("${DAYBOOK_TEST_DIR}/a") == "/srv/vaults/a");
    // Collapsing an undefined variable to nothing would point the app at "/a"
    // and quietly create a second, empty vault directory.
    Check("an undefined variable is left as written",
        AppPaths.Expand("$DAYBOOK_NOT_SET/a") == "$DAYBOOK_NOT_SET/a");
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
    Environment.SetEnvironmentVariable("DAYBOOK_TEST_DIR", null);

    // An unexpanded variable must not be taken literally. A desktop session
    // routinely lacks a variable that is set in a shell rc, and treating
    // "$MYVAULTS/data" as a relative path creates a directory actually named
    // "$MYVAULTS" under the app folder, reports it as a location the user
    // chose, and shows an empty folder list while their vaults sit elsewhere.
    File.WriteAllText(pointer, """{"dataDirectory": "$DAYBOOK_NOT_SET/data"}""");
    var unset = AppPaths.Resolve(app);
    Check("an unset variable falls back to the default",
        unset.DataDirectory == AppPaths.DefaultDataDirectory, unset.DataDirectory);
    Check("an unset variable is not reported as a chosen location",
        !unset.DataDirectoryIsConfigured);
    Check("an unset variable is explained", unset.PointerError is not null, unset.PointerError);
    Check("no directory named after the variable was invented",
        !Directory.Exists(Path.Combine(app, "$DAYBOOK_NOT_SET")));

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
    Environment.SetEnvironmentVariable("DAYBOOK_TEST_ROOT", Path.Combine(root, "via-env"));
    File.WriteAllText(pointer, """{"dataDirectory": "$DAYBOOK_TEST_ROOT/data"}""");
    var viaEnv = AppPaths.Resolve(app);
    Check("a set variable resolves",
        viaEnv.DataDirectory == Path.Combine(root, "via-env", "data"), viaEnv.DataDirectory);
    Check("a set variable is not an error", viaEnv.PointerError is null, viaEnv.PointerError);
    Environment.SetEnvironmentVariable("DAYBOOK_TEST_ROOT", null);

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

// ---- Migration from the previous name ----
{
    var home = Path.Combine(root, "rename");

    // The shape the old name left behind: the vaults in "Folders" and the
    // backups in a sibling directory beside it, both inside one parent.
    var legacy = Path.Combine(home, "SoWrite");
    Directory.CreateDirectory(Path.Combine(legacy, "Folders"));
    Directory.CreateDirectory(Path.Combine(legacy, "Folders Backups"));
    File.WriteAllText(Path.Combine(legacy, "Folders", "Alpha.swv"), "vault");
    File.WriteAllText(Path.Combine(legacy, "Folders Backups", "Alpha.zip"), "backup");

    var current = Path.Combine(home, "Daybook");

    var moved = AppPaths.MoveLegacyDirectory(legacy, current);
    Check("the old directory is carried over", moved is not null && moved.Error is null,
        moved?.Error);
    Check("the vaults arrive under the new name",
        File.ReadAllText(Path.Combine(current, "Folders", "Alpha.swv")) == "vault");

    // The backups are a sibling of the vault directory rather than inside it,
    // so a migration that moved only "Folders" would silently strand them.
    Check("the backups come with them",
        File.ReadAllText(Path.Combine(current, "Folders Backups", "Alpha.zip")) == "backup");
    Check("nothing is left under the old name", !Directory.Exists(legacy));

    // Every launch after the first.
    Check("a second run finds nothing to do", AppPaths.MoveLegacyDirectory(legacy, current) is null);

    // Both present is the case that must not be resolved by guessing. A merge
    // would have to decide which "Alpha.swv" wins, and picking silently is how
    // the wrong one gets overwritten.
    var rival = Path.Combine(home, "rival");
    var rivalLegacy = Path.Combine(rival, "SoWrite");
    var rivalCurrent = Path.Combine(rival, "Daybook");
    Directory.CreateDirectory(rivalLegacy);
    Directory.CreateDirectory(rivalCurrent);
    File.WriteAllText(Path.Combine(rivalLegacy, "Alpha.swv"), "old");
    File.WriteAllText(Path.Combine(rivalCurrent, "Alpha.swv"), "new");

    Check("an occupied destination is refused",
        AppPaths.MoveLegacyDirectory(rivalLegacy, rivalCurrent) is null);
    Check("the destination is left exactly as it was",
        File.ReadAllText(Path.Combine(rivalCurrent, "Alpha.swv")) == "new");
    Check("and the old directory is not deleted either",
        File.ReadAllText(Path.Combine(rivalLegacy, "Alpha.swv")) == "old");

    // A fresh install has nothing to migrate, and must not be given an empty
    // directory that later reads as "already migrated".
    var fresh = Path.Combine(home, "fresh");
    var freshCurrent = Path.Combine(fresh, "Daybook");
    Check("a fresh install migrates nothing",
        AppPaths.MoveLegacyDirectory(Path.Combine(fresh, "SoWrite"), freshCurrent) is null);
    Check("and no directory is created for it", !Directory.Exists(freshCurrent));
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

    // A tracker beside the vaults. The plan globbed "*.swv" for a long time
    // after trackers arrived, so a relocation left every tracker behind at the
    // old path without saying so — the whole history of whatever was being
    // tracked, silently orphaned. This is the case that caught it.
    var trackerPath = new TrackerStore(from).Create("Steps");
    var trackerName = Path.GetFileName(trackerPath);

    File.WriteAllText(Path.Combine(from, "notes.txt"), "not a vault");

    var fromSettings = Path.Combine(from, "settings.json");
    var toSettings = Path.Combine(to, "settings.json");
    File.WriteAllText(fromSettings, """{"theme":"Dark"}""");

    var plan = StorageRelocator.Plan(from, to, fromSettings, toSettings);
    Check("the plan counts every managed file", plan.Files.Count == 3, string.Join(",", plan.Files));
    Check("the plan includes the tracker", plan.Files.Contains(trackerName),
        string.Join(",", plan.Files));
    Check("the plan includes the settings file", plan.MovesSettings);
    Check("nothing collides in an empty destination", !plan.HasCollisions);
    Check("a clean plan validates", StorageRelocator.Validate(plan, to, toSettings) is null);

    // Moving onto itself is a no-op, not a self-destructive shuffle.
    var samePlan = StorageRelocator.Plan(from, from, fromSettings, fromSettings);
    Check("moving to the same location plans nothing", samePlan.IsEmpty);

    Check("a clean move reports no failure",
        StorageRelocator.Move(plan, from, to, fromSettings, toSettings) is null);
    Check("both vaults arrived", new VaultStore(to).ListFolders().Count == 2);
    Check("the tracker arrived too", File.Exists(Path.Combine(to, trackerName)));
    Check("the source directory has nothing managed left",
        !Directory.EnumerateFiles(from)
            .Any(f => VaultFileIo.IsManagedFileName(Path.GetFileName(f))));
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

// ---- The order the lists are dragged into ----
{
    var orderDir = Path.Combine(root, "order");
    Directory.CreateDirectory(orderDir);

    var orderStore = new VaultStore(orderDir);

    // Created oldest first, then backdated so "most recent" is unambiguous.
    // Real files: the whole point is that the order is keyed to what is on disk.
    var alpha = orderStore.CreateFolder("Alpha");
    var beta = orderStore.CreateFolder("Beta");
    var gamma = orderStore.CreateFolder("Gamma");

    void Backdate(string path, int daysAgo)
    {
        var file = orderStore.ReadFile(path);
        file.Modified = DateTime.UtcNow.AddDays(-daysAgo);
        orderStore.Save(path, file);
    }

    Backdate(alpha, 3);
    Backdate(beta, 2);
    Backdate(gamma, 1);

    string Listed(VaultStore s) => string.Join(", ", s.ListFolders().Select(f => f.Title));

    // The migration case: no order file yet, so the list is exactly the
    // most-recently-changed order it has always had.
    Check("with no order file, folders list newest first",
        Listed(new VaultStore(orderDir)) == "Gamma, Beta, Alpha", Listed(new VaultStore(orderDir)));
    Check("and no order file is written just by listing",
        !File.Exists(Path.Combine(orderDir, VaultFileIo.OrderFileName)));

    // Arrange the other way round.
    var order = new ListOrderStore(orderDir);
    Check("recording an order reports success",
        order.Remember(ListOrderStore.Kind.Folders, new[] { alpha, beta, gamma }));

    Check("a fresh store reads the recorded order",
        Listed(new VaultStore(orderDir)) == "Alpha, Beta, Gamma", Listed(new VaultStore(orderDir)));

    // Recency would put Gamma first; touching it must not move it any more.
    Backdate(gamma, 0);
    Check("editing a folder no longer reshuffles the list",
        Listed(new VaultStore(orderDir)) == "Alpha, Beta, Gamma", Listed(new VaultStore(orderDir)));

    // ---- A new folder has no place in the file yet ----
    var delta = orderStore.CreateFolder("Delta");
    Check("a folder the order file has never seen goes to the top",
        Listed(new VaultStore(orderDir)) == "Delta, Alpha, Beta, Gamma",
        Listed(new VaultStore(orderDir)));

    // ---- Names left behind by a deletion ----
    orderStore.DeleteFolder(beta);
    Check("a deleted folder's name in the file disturbs nothing",
        Listed(new VaultStore(orderDir)) == "Delta, Alpha, Gamma",
        Listed(new VaultStore(orderDir)));

    // ---- Folders and trackers share the file without treading on each other ----
    //
    // Each store holds its own instance of the order store, so the copy in
    // memory goes stale the moment the other list saves. Writing that stale copy
    // back would silently revert the other screen's order — which is why
    // Remember re-reads before it writes, and is what this pins.
    var trackerStore = new TrackerStore(orderDir);
    var one = trackerStore.Create("Steps");
    var two = trackerStore.Create("Water");

    var foldersNow = new ListOrderStore(orderDir);
    var trackersNow = new ListOrderStore(orderDir);   // deliberately a second, independent copy

    foldersNow.Remember(ListOrderStore.Kind.Folders, new[] { delta, gamma, alpha });
    trackersNow.Remember(ListOrderStore.Kind.Trackers, new[] { two, one });

    var reread = new ListOrderStore(orderDir);
    Check("the tracker order was written",
        string.Join(", ", reread.Stored(ListOrderStore.Kind.Trackers))
            == "Water.swt, Steps.swt",
        string.Join(", ", reread.Stored(ListOrderStore.Kind.Trackers)));
    // By name, not by count: the stale copy this guards against holds three
    // folder names too — the previous three, in the previous order — so a count
    // passes against exactly the bug being tested.
    Check("and the folder order written a moment earlier survived it",
        string.Join(", ", reread.Stored(ListOrderStore.Kind.Folders))
            == string.Join(", ", new[] { delta, gamma, alpha }.Select(Path.GetFileName)),
        string.Join(", ", reread.Stored(ListOrderStore.Kind.Folders)));
    Check("both lists come out in their own recorded order",
        Listed(new VaultStore(orderDir)) == "Delta, Gamma, Alpha"
        && string.Join(", ", new TrackerStore(orderDir).List().Select(t => t.Title))
            == "Water, Steps",
        Listed(new VaultStore(orderDir)) + " | "
            + string.Join(", ", new TrackerStore(orderDir).List().Select(t => t.Title)));

    // ---- The file counts as one of ours ----
    //
    // An unrecognised file in the vault directory switches off the hardening for
    // every encrypted file beside it, so a new file name has to be registered.
    Check("the order file is recognised as managed",
        VaultFileIo.IsManagedFileName(VaultFileIo.OrderFileName));

    if (!OperatingSystem.IsWindows())
    {
        Check("the order file is written 0600",
            File.GetUnixFileMode(Path.Combine(orderDir, VaultFileIo.OrderFileName))
                == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
            File.GetUnixFileMode(Path.Combine(orderDir, VaultFileIo.OrderFileName)).ToString());

        var mode = File.GetUnixFileMode(orderDir);
        Check("and the directory it is in stays owner-only",
            mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
            mode.ToString());
    }

    // ---- A damaged order file costs an arrangement, not the folders ----
    //
    // Backdated first so the expected order cannot come out of two files created
    // milliseconds apart: Delta and Gamma were, and which of them sorted first
    // was a coin toss.
    Backdate(delta, 5);

    // Still the recorded order at this point, and deliberately not the recency
    // one — so the check below can only pass if the damaged file really did
    // change the answer.
    Check("the recorded order is in force before the file is damaged",
        Listed(new VaultStore(orderDir)) == "Delta, Gamma, Alpha",
        Listed(new VaultStore(orderDir)));

    File.WriteAllText(Path.Combine(orderDir, VaultFileIo.OrderFileName), "{ this is not json");
    Check("an unreadable order file falls back to newest first",
        Listed(new VaultStore(orderDir)) == "Gamma, Alpha, Delta",
        Listed(new VaultStore(orderDir)));
    Check("and the folders themselves are all still there",
        new VaultStore(orderDir).ListFolders().Count == 3);
}

// ---- "Always sort by most recent" ----
//
// The preference overrides the arrangement without destroying it. That is the
// whole promise made in the settings dialog, and the thing that would be
// expensive to get wrong: an order the user spent time on, silently gone.
{
    var sortDir = Path.Combine(root, "always-recent");
    Directory.CreateDirectory(sortDir);

    var sortStore = new VaultStore(sortDir);
    var one = sortStore.CreateFolder("One");
    var two = sortStore.CreateFolder("Two");
    var three = sortStore.CreateFolder("Three");

    void Stamp(string path, int daysAgo)
    {
        var file = sortStore.ReadFile(path);
        file.Modified = DateTime.UtcNow.AddDays(-daysAgo);
        sortStore.Save(path, file);
    }

    Stamp(one, 3);
    Stamp(two, 2);
    Stamp(three, 1);

    // An arrangement that is deliberately the opposite of recency.
    new ListOrderStore(sortDir).Remember(ListOrderStore.Kind.Folders, new[] { one, two, three });

    string Listed() => string.Join(", ", new VaultStore(sortDir).ListFolders().Select(f => f.Title));

    Check("the arrangement is in force with the preference off",
        Listed() == "One, Two, Three", Listed());

    try
    {
        ListOrderStore.AlwaysSortByRecent = true;

        Check("the preference overrides the arrangement",
            Listed() == "Three, Two, One", Listed());

        // Editing a folder now moves it, which is the point of the preference.
        Stamp(one, 0);
        Check("and the newest edit comes to the top",
            Listed() == "One, Three, Two", Listed());

        Check("the arrangement is still in the file, untouched",
            string.Join(", ", new ListOrderStore(sortDir).Stored(ListOrderStore.Kind.Folders))
                == string.Join(", ", new[] { one, two, three }.Select(Path.GetFileName)),
            string.Join(", ", new ListOrderStore(sortDir).Stored(ListOrderStore.Kind.Folders)));
    }
    finally
    {
        // A static that leaked into the blocks below would silently re-sort
        // every list they check.
        ListOrderStore.AlwaysSortByRecent = false;
    }

    Check("turning the preference off brings the arrangement back",
        Listed() == "One, Two, Three", Listed());

    // ---- Documents: the listing may be sorted, the file may not ----
    //
    // A document list sorted in place would be written straight back by Flush,
    // so turning the preference on would rewrite the order in the vault and
    // turning it off again would restore nothing.
    {
        var tabData = new TabData { Title = "Main" };
        tabData.Documents = new List<DocumentData>
        {
            new() { Title = "Oldest", Modified = DateTime.UtcNow.AddDays(-5) },
            new() { Title = "Middle", Modified = DateTime.UtcNow.AddDays(-3) },
            new() { Title = "Newest", Modified = DateTime.UtcNow.AddDays(-1) },
        };

        var tab = new TabViewModel(tabData);

        string Stored() => string.Join(", ", tab.Documents.Select(d => d.Title));
        string Shown() => string.Join(", ", tab.VisibleDocuments.Select(d => d.Title));

        Check("the listing follows the stored order with the preference off",
            Shown() == "Oldest, Middle, Newest", Shown());

        try
        {
            ListOrderStore.AlwaysSortByRecent = true;
            tab.RefreshVisibleOrder();

            Check("the listing sorts newest first with it on", Shown() == "Newest, Middle, Oldest",
                Shown());
            Check("while the stored order is left alone", Stored() == "Oldest, Middle, Newest",
                Stored());

            var written = string.Join(", ", tab.Flush().Documents!.Select(d => d.Title));
            Check("and a save writes the stored order, not the sorted one",
                written == "Oldest, Middle, Newest", written);
        }
        finally
        {
            ListOrderStore.AlwaysSortByRecent = false;
        }

        tab.RefreshVisibleOrder();
        Check("the listing returns to the stored order", Shown() == "Oldest, Middle, Newest", Shown());

        // The listing is the same objects, so the open document survives a
        // re-sort rather than being reselected by position.
        Check("the listing holds the very same documents",
            tab.VisibleDocuments.SequenceEqual(tab.Documents));
    }

    // ---- The preference itself has to survive a restart ----
    {
        var prefFile = Path.Combine(sortDir, "sorting-settings.json");
        var service = new SettingsService(prefFile);
        service.Load();
        service.Current.AlwaysSortByRecent = true;
        service.Save();

        var reloaded = new SettingsService(prefFile);
        reloaded.Load();
        Check("the sort preference survives a reload", reloaded.Current.AlwaysSortByRecent);
        Check("and is off by default", !new AppSettings().AlwaysSortByRecent);
    }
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

    // The temp file the save goes through, which is where the contents of an
    // unprotected folder briefly lived under the umask — 0644 on most systems —
    // until it was tightened after the rename. The directory being 0700 usually
    // hid that, but not when storage points at a directory of the user's own:
    // TryRestrictDirectory leaves such a directory alone by design.
    //
    // Written directly rather than raced against a real save, because the window
    // being closed is exactly the thing that makes it unobservable from outside.
    {
        var tmpProbe = Path.Combine(Path.GetDirectoryName(made)!, "probe.swv.tmp");
        VaultFileIo.WriteRestricted(tmpProbe, "{\"secret\":\"in the clear\"}");

        // Pre-created world-readable, which is the case that actually bites:
        // UnixCreateMode applies only on creation, so truncating an existing
        // file would keep whatever mode it already had. It also makes this
        // check independent of the machine's umask — on a 0077 umask an
        // ordinary write happens to produce 0600 and proves nothing.
        var leftover = Path.Combine(Path.GetDirectoryName(made)!, "leftover.swv.tmp");
        File.WriteAllText(leftover, "old");
        File.SetUnixFileMode(leftover,
            UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Check("the leftover starts out readable by everyone",
            (File.GetUnixFileMode(leftover) & UnixFileMode.OtherRead) != 0);

        VaultFileIo.WriteRestricted(leftover, "{\"secret\":\"rewritten\"}");
        Check("rewriting a leftover temp file makes it owner-only",
            File.GetUnixFileMode(leftover) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
            File.GetUnixFileMode(leftover).ToString());
        Check("and it holds the new contents",
            File.ReadAllText(leftover).Contains("rewritten"));
        File.Delete(leftover);

        Check("the temp file is owner-only from the moment it exists",
            File.GetUnixFileMode(tmpProbe) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
            File.GetUnixFileMode(tmpProbe).ToString());
        Check("and nobody else can read it",
            (File.GetUnixFileMode(tmpProbe)
             & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0);
        Check("while still writing what it was given",
            File.ReadAllText(tmpProbe).Contains("in the clear"));

        // A leftover .tmp from an interrupted save is recognised as ours, so it
        // does not stop the directory being hardened.
        Check("a leftover temp file is still a managed name",
            VaultFileIo.IsManagedFileName(Path.GetFileName(tmpProbe)));

        File.Delete(tmpProbe);
    }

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
    // "/opt/daybook-old" must not count as living inside "/opt/daybook".
    Check("a sibling with a shared prefix is not inside",
        !AppPaths.IsUnder("/opt/daybook-old/x", "/opt/daybook"));
}

// ---- Tracker: model invariants ----
{
    // Everything wrong at once, which is what a hand-edited or half-migrated
    // file actually looks like: a duplicate id, a blank id, a log pointing at
    // an item that does not exist, logs out of order, and an absurd goal.
    var messy = new TrackerData
    {
        ActiveItemId = "ghost",
        Items =
        {
            new TrackerItem { Id = "a", Name = "Coffee", LegacyGoalMinutes = 90 },
            // int.MaxValue rather than a big literal: this fixture once held
            // 999,999 minutes, which was absurd against the week-long cap and
            // then quietly fell *under* the ceiling when goals grew to years,
            // leaving the clamp untested. Nothing can outgrow this one.
            new TrackerItem { Id = "a", Name = "Tea", LegacyGoalMinutes = int.MaxValue },
            new TrackerItem { Id = "  ", Name = "   " },
        },
        Logs =
        {
            new TrackerLog { Id = "", ItemId = "a", Timestamp = When(2026, 3, 2, 9, 0) },
            new TrackerLog { ItemId = "nope", Timestamp = When(2026, 3, 1, 9, 0) },
        },
    }.Normalize();

    Check("duplicate item ids are made distinct",
        messy.Items.Select(i => i.Id).Distinct().Count() == 3);
    Check("a blank item id is replaced", !string.IsNullOrWhiteSpace(messy.Items[2].Id));
    Check("a blank item name falls back", messy.Items[2].Name == TrackerData.DefaultItemName);
    Check("an absurd goal is clamped", messy.Items[1].Goals!.Single().Target == TrackerData.MaxGoalMinutes);
    Check("an unknown active item falls back to a real one",
        messy.Items.Any(i => i.Id == messy.ActiveItemId));
    Check("a blank log id is replaced", messy.Logs.All(l => !string.IsNullOrWhiteSpace(l.Id)));

    // The orphan is reattached rather than dropped. Deleting it would be
    // deleting history, which is the one thing this app exists to keep.
    Check("an orphaned log is kept, not dropped", messy.Logs.Count == 2);
    Check("an orphaned log is reattached to a real item",
        messy.Logs.All(l => messy.Items.Any(i => i.Id == l.ItemId)));

    // Not indexed blindly: if a regression drops a log rather than reordering
    // it, this has to report a failure, not throw and take every check after it
    // down with it.
    Check("logs come back oldest first",
        messy.Logs.Zip(messy.Logs.Skip(1)).All(p => p.First.Timestamp <= p.Second.Timestamp));

    var empty = new TrackerData().Normalize();
    Check("an empty tracker gains an item to log into", empty.Items.Count == 1);
    Check("and an active item that resolves", empty.ActiveItem is not null);

    // Hidden cards, from when they were one list for the whole tracker. Handed
    // to every item so nothing that was switched off reappears, merged with any
    // the item already had, and then gone from the tracker for good — left in
    // place it would go on re-hiding cards on every load.
    {
        var legacyJson = """
            { "items": [ { "id": "a", "name": "A" },
                         { "id": "b", "name": "B", "hiddenCards": ["unit", "unit", " "] } ],
              "ui": { "hiddenCards": ["sinceLast", "", "sinceLast"] } }
            """;
        var legacy = JsonSerializer.Deserialize<TrackerData>(legacyJson)!.Normalize();
        var a = legacy.Items.First(i => i.Id == "a");
        var b = legacy.Items.First(i => i.Id == "b");

        Check("a tracker-wide hidden card is hidden on every item",
            a.HiddenCards?.SequenceEqual(new[] { "sinceLast" }) == true
            && b.HiddenCards?.Contains("sinceLast") == true,
            $"{string.Join(",", a.HiddenCards ?? new())} | {string.Join(",", b.HiddenCards ?? new())}");
        Check("merged with what an item already hid, without duplicates or blanks",
            b.HiddenCards?.OrderBy(k => k).SequenceEqual(new[] { "sinceLast", "unit" }) == true,
            string.Join(",", b.HiddenCards ?? new()));
        Check("and the tracker-wide list is gone", legacy.Ui.HiddenCards is null);

        var written = JsonSerializer.Serialize(legacy, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
        var reread = JsonSerializer.Deserialize<TrackerData>(written)!;
        Check("so it is not written back to the file", reread.Ui.HiddenCards is null, written);

        // An item with nothing hidden carries no field, so trackers that never
        // touch the picker are unchanged on disk.
        Check("an item with every card showing stores nothing",
            new TrackerData().Normalize().Items[0].HiddenCards is null);
    }

    // Units and amounts, with every way a hand-edited file can get them wrong.
    // NaN is the one that matters: it is not merely a bad number, it spreads —
    // one of these in a Sum makes every statistic on the screen read as nothing
    // at all, permanently, with nothing visible to blame.
    var amounts = new TrackerData
    {
        Items =
        {
            new TrackerItem { Id = "a", Name = "Water", Unit = "  litres and litres and litres  " },
            new TrackerItem { Id = "b", Name = "Steps", Unit = "   ", LegacyDailyGoal = double.NaN },
            new TrackerItem { Id = "c", Name = "Rent", LegacyDailyGoal = -5 },
            new TrackerItem { Id = "d", Name = "Runs", LegacyDailyGoal = 1e30, LegacyDailyGoalKind = "  ATMOST " },
            new TrackerItem { Id = "e", Name = "Reads", LegacyDailyGoal = 3, LegacyDailyGoalKind = "sideways" },
        },
        Logs =
        {
            new TrackerLog { Id = "l1", ItemId = "a", Timestamp = When(2026, 3, 1, 9, 0), Amount = -3 },
            new TrackerLog { Id = "l2", ItemId = "a", Timestamp = When(2026, 3, 1, 10, 0), Amount = double.PositiveInfinity },
            new TrackerLog { Id = "l3", ItemId = "a", Timestamp = When(2026, 3, 1, 11, 0), Amount = double.NaN },
            new TrackerLog { Id = "l4", ItemId = "a", Timestamp = When(2026, 3, 1, 12, 0), Amount = 1e30 },
            new TrackerLog { Id = "l5", ItemId = "a", Timestamp = When(2026, 3, 1, 13, 0), Amount = 0.25 },
            new TrackerLog { Id = "l6", ItemId = "a", Timestamp = When(2026, 3, 1, 14, 0) },
        },
    }.Normalize();

    Check("a unit is trimmed and truncated to what a card can show",
        amounts.Items[0].Unit == "litres and litre", amounts.Items[0].Unit);
    Check("and its length is the model's own ceiling",
        amounts.Items[0].Unit!.Length == TrackerData.MaxUnitLength);
    Check("a blank unit becomes no unit at all",
        amounts.Items[1].Unit is null && !amounts.Items[1].HasUnit);
    Check("an item with a real unit reports having one", amounts.Items[0].HasUnit);

    // An unreadable goal word is rewritten as what it was read as, so the file
    // never keeps a value the app silently ignores.
    Check("an unknown goal word is rewritten, not left on disk",
        amounts.Items[4].Goals!.Single().Compare == "atLeast", amounts.Items[4].Goals![0].Compare);
    Check("and an odd casing is settled to the canonical spelling",
        amounts.Items[3].Goals!.Single().Compare == "atMost", amounts.Items[3].Goals![0].Compare);

    Check("a NaN daily goal becomes no goal", amounts.Items[1].Goals is null);
    Check("a negative daily goal becomes no goal", amounts.Items[2].Goals is null);
    Check("an absurd daily goal is clamped",
        amounts.Items[3].Goals!.Single().Target == TrackerData.MaxAmount);

    var byId = amounts.Logs.ToDictionary(l => l.Id);
    Check("a negative amount is floored at zero", byId["l1"].Amount == 0);
    Check("an infinite amount is floored at zero", byId["l2"].Amount == 0);
    Check("a NaN amount is floored at zero, not left to poison every sum",
        byId["l3"].Amount == 0);
    Check("an absurd amount is clamped", byId["l4"].Amount == TrackerData.MaxAmount);
    Check("an honest fractional amount is left alone", byId["l5"].Amount == 0.25);

    // The field stays absent rather than gaining a stored 1 on first load,
    // which is what keeps an amount-free tracker's file unchanged.
    Check("an entry that set no amount still has none after normalising",
        byId["l6"].Amount is null);
    Check("and counts as one", byId["l6"].Value == 1);
    Check("a fresh log counts as one", new TrackerLog().Value == 1);
    Check("a zero amount is a real value, not an absent one",
        byId["l1"].Value == 0);
}

// ---- Tracker store: round trip ----
var trackerRoot = Path.Combine(root, "trackers");
var trackers = new TrackerStore(trackerRoot) { LogTrust = new SettingsService(trackerRoot + ".json") };
{
    var (path, file, data) = trackers.OpenOrCreateDefault();
    Check("first run creates a tracker", File.Exists(path) && data is not null);
    Check("and it is unprotected", file.Protection is null);

    data!.Title = "Habits";
    data.ActiveItem.Name = "Coffee";
    data.ActiveItem.Goals = [new CardGoal { Measure = "sinceLast", Target = 45 }];

    // A deliberately non-local offset: the round trip has to preserve the
    // offset the entry was made under, not re-express it in the reader's zone.
    // If this field is ever narrowed to DateTime, this is what catches it.
    var logged = new DateTimeOffset(2026, 5, 4, 23, 15, 0, TimeSpan.FromMinutes(330));
    data.Logs.Add(new TrackerLog
    {
        ItemId = data.ActiveItem.Id,
        Timestamp = logged,
        Remark = "after dinner",
    });

    trackers.ApplyData(file, data, null);
    trackers.Save(path, file);

    var reread = trackers.OpenUnprotected(trackers.ReadFile(path));
    Check("tracker title persisted", reread.Title == "Habits");
    Check("item name persisted", reread.ActiveItem.Name == "Coffee");
    Check("goal persisted", reread.ActiveItem.Goals!.Single().Target == 45);

    var restored = reread.Logs.FirstOrDefault();
    Check("the entry survived the round trip", restored is not null);
    Check("remark persisted", restored?.Remark == "after dinner");
    Check("the exact instant survives", restored?.Timestamp == logged);
    Check("and so does the offset it was logged under",
        restored?.Timestamp.Offset == TimeSpan.FromMinutes(330),
        restored?.Timestamp.Offset.ToString());

    Check("the envelope carries the title for listing",
        trackers.ReadFile(path).Title == "Habits");
    Check("the tracker lists itself",
        trackers.List().Count == 1 && trackers.List()[0].Title == "Habits");

    // Reopening must not create a second file or reset anything.
    var (againPath, _, again) = trackers.OpenOrCreateDefault();
    Check("reopening returns the same file", againPath == path);
    Check("reopening does not lose the entry", again!.Logs.Count == 1);

    // Units, daily goals and fractional amounts survive the same trip.
    again.ActiveItem.Unit = "L";
    again.ActiveItem.Goals!.Add(new CardGoal { Measure = "total:today", Compare = "atMost", Target = 2.5 });
    again.Logs.Add(new TrackerLog
    {
        ItemId = again.ActiveItem.Id,
        Timestamp = logged.AddHours(1),
        Amount = 0.375,
    });

    var againFile = trackers.ReadFile(path);
    trackers.ApplyData(againFile, again, null);
    trackers.Save(path, againFile);

    var measured = trackers.OpenUnprotected(trackers.ReadFile(path));
    Check("a unit persists", measured.ActiveItem.Unit == "L");
    Check("a fractional daily goal persists", measured.ActiveItem.Goals!.Last().Target == 2.5);
    Check("and the way it is read persists with it",
        measured.ActiveItem.Goals!.Last().Comparison == GoalComparison.AtMost);
    Check("a fractional amount persists",
        measured.Logs.Any(l => l.Amount == 0.375));
    Check("and the older entry still carries no amount",
        measured.Logs.Any(l => l.Amount is null && l.Remark == "after dinner"));
}

// ---- A tracker written before amounts existed still reads correctly ----
//
// This is the migration test, and the whole reason there is no migration code:
// the format grew a field, and an older file gets the right answer purely
// because an absent amount means one. If this ever fails, the "null reads as
// one" contract has been broken somewhere and every historical tracker in
// existence quietly changed its numbers.
{
    var legacyDir = Path.Combine(root, "legacy-tracker");
    Directory.CreateDirectory(legacyDir);
    var legacy = new TrackerStore(legacyDir) { LogTrust = new SettingsService(legacyDir + ".json") };

    var (path, file, data) = legacy.OpenOrCreateDefault();
    data!.ActiveItem.Name = "Coffee";
    data.Logs.Add(new TrackerLog
    {
        ItemId = data.ActiveItem.Id,
        Timestamp = When(2026, 4, 1, 9, 0),
        Remark = "before amounts",
    });

    legacy.ApplyData(file, data, null);
    legacy.Save(path, file);

    // Prove the field really is absent from the payload rather than written as
    // a null — a stored "amount":null would pass every check below while
    // meaning something different on disk.
    var payload = File.ReadAllText(path);
    Check("no amount is written for an ordinary entry",
        !payload.Contains("\"amount\"", StringComparison.Ordinal));

    // Now rewrite the version stamp to the pre-amount value, so what is read
    // back really is a file from before this change rather than one this build
    // just produced.
    File.WriteAllText(path, payload.Replace("\"v\":5", "\"v\":4", StringComparison.Ordinal));

    var reread = legacy.OpenUnprotected(legacy.ReadFile(path));
    var entry = reread.Logs.Single();

    Check("an entry from before amounts still has none", entry.Amount is null);
    Check("and counts as exactly one", entry.Value == 1);
    Check("its item has no unit", reread.ActiveItem.Unit is null);
    Check("and no goals nobody set", reread.ActiveItem.Goals is null);
    Check("the file is stamped forward on load", reread.Version == TrackerData.CurrentVersion);

    var now = When(2026, 4, 1, 12, 0);
    Check("and every statistic reads exactly as it did",
        TrackerStats.Total(reread.Logs, StatWindow.AllTime, now) == 1);
}

// ---- Tracker store: protection reuses the vault mechanism ----
{
    var path = Path.Combine(trackerRoot, "locked" + TrackerStore.Extension);
    var data = TrackerData.CreateDefault();
    data.Title = "Locked tracker";
    data.Logs.Add(new TrackerLog
    {
        ItemId = data.ActiveItem.Id,
        Timestamp = DateTimeOffset.Now,
        Remark = "confidential remark",
    });

    var file = new VaultFile();
    var key = SecretKey.Create("tracker-pass", fast);
    trackers.ApplyData(file, data, key);
    trackers.Save(path, file);

    var raw = File.ReadAllText(path);
    Check("a protected tracker keeps no plaintext payload", !raw.Contains("confidential remark"));
    Check("its title stays readable while locked", raw.Contains("Locked tracker"));

    Check("the right password opens it",
        trackers.TryOpenProtected(trackers.ReadFile(path), "tracker-pass", out _, out var opened)
        && opened!.Logs.FirstOrDefault()?.Remark == "confidential remark");
    Check("the wrong password does not",
        !trackers.TryOpenProtected(trackers.ReadFile(path), "nope", out _, out _));

    // Opening it needs a password, so the caller has to be told rather than
    // handed an exception on the ordinary startup path.
    var lockedDefault = Path.Combine(trackerRoot, TrackerStore.DefaultFileName);
    File.Copy(path, lockedDefault, overwrite: true);
    var (_, envelope, none) = trackers.OpenOrCreateDefault();
    Check("a protected default tracker reports as locked rather than throwing",
        none is null && envelope.Protection is not null);
    File.Delete(lockedDefault);
}

// ---- Trackers stay out of the folder list ----
{
    var mixed = Path.Combine(root, "mixed");
    var mixedVaults = new VaultStore(mixed);
    mixedVaults.CreateFolder("Real folder");
    var mixedTrackers = new TrackerStore(mixed) { LogTrust = new SettingsService(mixed + ".json") };
    mixedTrackers.OpenOrCreateDefault();

    Check("a tracker does not appear among the folders",
        mixedVaults.ListFolders().Count == 1 && mixedVaults.ListFolders()[0].Title == "Real folder");
    Check("and the folders do not appear among the trackers",
        mixedTrackers.List().Count == 1);
}

// ---- Directory hardening survives a tracker sitting beside the vaults ----
if (!OperatingSystem.IsWindows())
{
    var shared = Path.Combine(root, "shared-dir");
    var vaultsThere = new VaultStore(shared);
    vaultsThere.CreateFolder("Notes");
    new TrackerStore(shared) { LogTrust = new SettingsService(shared + ".json") }.OpenOrCreateDefault();

    // Back to what an install created before the hardening existed looks like.
    File.SetUnixFileMode(shared,
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

    VaultFileIo.TryRestrictDirectory(shared);

    // The bug this guards: an unrecognised extension made the directory look
    // like it belonged to the user, so hardening bailed out and every folder
    // title stayed world-readable — silently, and for the vaults too.
    var mode = File.GetUnixFileMode(shared);
    Check("a tracker beside the vaults does not disable directory hardening",
        (mode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
        mode.ToString());

    // The other half of the rule still has to hold, or the fix went too far.
    var usersOwn = Path.Combine(root, "users-own");
    Directory.CreateDirectory(usersOwn);
    new VaultStore(usersOwn).CreateFolder("Notes");
    File.WriteAllText(Path.Combine(usersOwn, "tax-return.pdf"), "not ours");
    File.SetUnixFileMode(usersOwn,
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

    VaultFileIo.TryRestrictDirectory(usersOwn);
    Check("a directory holding the user's own files is still left alone",
        (File.GetUnixFileMode(usersOwn) & UnixFileMode.OtherRead) != 0);
}

// ---- Tracker import ----
{
    // Shaped like a real export from the HTML tracker, including everything
    // that made it awkward: a day marker, a log for an item that is not in the
    // list, a stringly-typed goal and timestamp, a blank remark, and entries
    // out of order.
    var export = """
    {
      "version": 2,
      "activeItemId": "default-item",
      "title": "Tracker bro v2",
      "items": [
        { "id": "default-item", "name": "Main Item", "goalMinutes": 75 },
        { "id": "item-2", "name": "Coffee", "goalMinutes": "30" }
      ],
      "logs": [
        { "timestamp": 1767225600000, "itemId": "default-item", "remark": "later entry" },
        { "timestamp": 1767139200000, "itemId": "default-item", "remark": "" },
        { "timestamp": 1767142800000, "newDay": true, "itemId": "default-item" },
        { "timestamp": "1767146400000", "itemId": "item-2" },
        { "timestamp": 1767150000000, "itemId": "smoke" },
        { "itemId": "default-item", "remark": "no timestamp at all" }
      ],
      "settings": {
        "theme": "dark",
        "todayDistributionCollapsed": true,
        "historicalDistributionCollapsed": false
      }
    }
    """;

    var (imported, report) = TrackerImport.Parse(export);

    Check("import kept both items", report.Items == 2, report.Items.ToString());
    Check("import kept the real entries", report.Logs == 4, report.Logs.ToString());
    Check("import dropped the day marker", report.SkippedDayMarkers == 1);
    Check("import counted the unusable record", report.SkippedInvalid == 1);

    Check("import kept the title", imported.Title == "Tracker bro v2");
    Check("a stringly-typed goal is read", imported.Items[1].Goals!.Single() is { Measure: "sinceLast", Target: 30 });
    Check("a stringly-typed timestamp is read",
        imported.Logs.Any(l => l.ItemId == imported.Items[1].Id));

    Check("imported entries are sorted oldest first",
        imported.Logs.Zip(imported.Logs.Skip(1)).All(p => p.First.Timestamp <= p.Second.Timestamp));
    Check("every imported entry got an id",
        imported.Logs.Select(l => l.Id).Distinct().Count() == imported.Logs.Count);
    Check("a blank remark becomes no remark",
        imported.Logs.All(l => l.Remark != ""));

    // The log filed under the source's legacy item id has nowhere valid to go;
    // it must be reattached and visible, not silently discarded.
    Check("a log for an unknown item is reattached, not lost",
        imported.Logs.All(l => imported.Items.Any(i => i.Id == l.ItemId)));

    Check("collapse state carried across", imported.Ui.DistributionCollapsed);
    Check("and the other one did too", !imported.Ui.HistoricalCollapsed);

    // 1767139200000 is 2025-12-31 00:00:00 UTC. Whatever zone this machine is
    // in, the imported entry has to name the same instant.
    var earliest = imported.Logs.FirstOrDefault();
    Check("the imported instant is preserved exactly",
        earliest?.Timestamp.ToUnixTimeMilliseconds() == 1767139200000,
        earliest?.Timestamp.ToString("O"));

    // Old entries keep the offset their own date had, not today's. In a zone
    // with DST that means a January and a July entry disagree — which is the
    // whole reason the offset is stored per entry. Asked of the two dates
    // themselves, not SupportsDaylightSavingTime: that is true of any zone that
    // ever had DST — India's, from the 1940s — so it ran this check in zones
    // where the two offsets are rightly the same.
    if (TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(1767139200000))
        != TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(1751328000000)))
    {
        var winter = TrackerImport.Parse("""[{"timestamp":1767139200000}]""").Data.Logs.FirstOrDefault();
        var summer = TrackerImport.Parse("""[{"timestamp":1751328000000}]""").Data.Logs.FirstOrDefault();
        Check("an imported entry carries the offset of its own date",
            winter is not null && summer is not null
            && winter.Timestamp.Offset != summer.Timestamp.Offset,
            $"{winter?.Timestamp.Offset} vs {summer?.Timestamp.Offset}");
    }

    // The oldest backups are a bare array with no wrapper at all.
    var (bare, bareReport) = TrackerImport.Parse("""[{"timestamp":1767139200000,"remark":"old"}]""");
    Check("a bare log array still imports",
        bareReport.Logs == 1 && bare.Logs.FirstOrDefault()?.Remark == "old");
    Check("and gets an item to belong to",
        bare.Items.Count == 1 && bare.Logs.FirstOrDefault()?.ItemId == bare.Items[0].Id);

    var rejected = 0;
    foreach (var bad in new[] { "not json at all", "\"a string\"", """{"title":"no logs here"}""" })
    {
        try { TrackerImport.Parse(bad); }
        catch (TrackerImportException) { rejected++; }
    }
    Check("junk is rejected with a usable error", rejected == 3, rejected.ToString());

    // Amounts and units. The source format never carried them, but this parser
    // is also what reads a file someone has hand-edited or re-exported, so it
    // takes a number or a quoted one, and leans on Normalize for the rest.
    var (measured, measuredReport) = TrackerImport.Parse("""
        {
          "items": [
            {"id":"a","name":"Water","unit":"L","dailyGoal":2.5},
            {"id":"b","name":"Steps"}
          ],
          "logs": [
            {"itemId":"a","timestamp":1767139200000,"amount":0.5},
            {"itemId":"a","timestamp":1767142800000,"amount":"1.25"},
            {"itemId":"a","timestamp":1767146400000},
            {"itemId":"a","timestamp":1767150000000,"amount":"not a number"},
            {"itemId":"b","timestamp":1767153600000,"amount":-4}
          ]
        }
        """);

    var water = measured.Items.Single(i => i.Name == "Water");
    Check("an imported unit is kept", water.Unit == "L");
    Check("an imported daily goal is kept", water.Goals!.Any(g => g is { Measure: "total:today", Target: 2.5 }));
    Check("an item with no unit gets none",
        measured.Items.Single(i => i.Name == "Steps").Unit is null);

    var waterLogs = measured.LogsFor(water.Id).ToList();
    Check("a numeric amount is read", waterLogs[0].Amount == 0.5);
    Check("a quoted amount is read too", waterLogs[1].Amount == 1.25);
    Check("an entry with no amount keeps none", waterLogs[2].Amount is null);
    Check("and counts as one", waterLogs[2].Value == 1);

    // An unreadable amount costs the amount, not the entry: the timestamp is
    // the part that makes it history, and dropping the row would be dropping
    // the very thing the import exists to rescue.
    Check("an unparseable amount leaves the entry intact",
        waterLogs[3].Amount is null && waterLogs[3].Value == 1);

    Check("a negative waterLogs amount is clamped by Normalize",
        measured.Logs.Single(l => l.ItemId != water.Id).Amount == 0);

    // The report counts records, and an amount neither creates nor destroys
    // one — so it deliberately gains no new figure.
    Check("the report still counts rows, not quantity", measuredReport.Logs == 5,
        measuredReport.Logs.ToString());
    Check("and nothing was treated as invalid", measuredReport.SkippedInvalid == 0);
}

// ---- Amounts fold into every statistic ----
//
// The claim this whole design rests on: because an absent amount reads as one,
// summing amounts and counting rows are the same operation on a tracker that
// sets none. That equality is what makes "opt in with a unit" a decision about
// presentation rather than a second code path through the statistics — so it is
// asserted directly rather than left implied.
{
    var now = When(2026, 4, 15, 12, 0);

    // Three copies of one history: no amounts, every amount explicitly 1, and
    // real fractional amounts. The first two must agree on every figure.
    TrackerLog At(DateTimeOffset at, double? amount = null) =>
        new() { ItemId = "x", Timestamp = at, Amount = amount };

    var when = new[]
    {
        When(2026, 4, 13, 9, 0),
        When(2026, 4, 13, 9, 30),
        When(2026, 4, 14, 17, 0),
        When(2026, 4, 15, 8, 0),
        When(2026, 4, 15, 8, 15),
        When(2026, 4, 15, 21, 0),
    };

    var bare = when.Select(w => At(w)).ToList();
    var ones = when.Select(w => At(w, 1)).ToList();

    Check("a bare history and an all-ones history agree on the total",
        TrackerStats.Total(bare, StatWindow.AllTime, now)
            == TrackerStats.Total(ones, StatWindow.AllTime, now));
    Check("and on today's total",
        TrackerStats.Total(bare, StatWindow.Today, now)
            == TrackerStats.Total(ones, StatWindow.Today, now));
    Check("and on the rolling average",
        Near(TrackerStats.AveragePerDay(bare, StatWindow.Rolling(7), now),
            TrackerStats.AveragePerDay(ones, StatWindow.Rolling(7), now) ?? -1));
    Check("and on the weekday average",
        Near(TrackerStats.AverageFor(bare, DayOfWeek.Wednesday, now),
            TrackerStats.AverageFor(ones, DayOfWeek.Wednesday, now) ?? -1));
    Check("and on the hourly distribution",
        TrackerStats.HourlyDistribution(bare, StatWindow.AllTime, now)
            .SequenceEqual(TrackerStats.HourlyDistribution(ones, StatWindow.AllTime, now)));
    Check("and on the daily counts",
        TrackerStats.DailyCounts(bare).OrderBy(p => p.Key)
            .SequenceEqual(TrackerStats.DailyCounts(ones).OrderBy(p => p.Key)));
    Check("and on the month grid",
        TrackerStats.Month(bare, 2026, 4, now).Select(d => d.Total)
            .SequenceEqual(TrackerStats.Month(ones, 2026, 4, now).Select(d => d.Total)));

    // And the figure a bare history gives is still the entry count it always
    // was, so nothing about an existing tracker moved.
    Check("a bare history's total is its entry count",
        TrackerStats.Total(bare, StatWindow.AllTime, now) == 6);

    // Now real amounts, against sums worked out by hand.
    var measured = new List<TrackerLog>
    {
        At(when[0], 0.5),
        At(when[1], 0.25),
        At(when[2], 2),
        At(when[3], 0.5),
        At(when[4], 1.25),
        At(when[5]),          // no amount: counts as 1
    };

    Check("amounts are summed, not counted",
        Near(TrackerStats.Total(measured, StatWindow.AllTime, now), 5.5));
    Check("today's total sums only today's amounts",
        Near(TrackerStats.Total(measured, StatWindow.Today, now), 2.75));

    var hourly = TrackerStats.HourlyDistribution(measured, StatWindow.AllTime, now);
    Check("an hour holding two entries sums them",
        Near(hourly[9], 0.75), hourly[9].ToString());
    Check("and an hour holding one carries its amount",
        Near(hourly[17], 2), hourly[17].ToString());

    var daily = TrackerStats.DailyCounts(measured);
    Check("a day's total sums its amounts",
        Near(daily[new DateOnly(2026, 4, 13)], 0.75));

    var april = TrackerStats.Month(measured, 2026, 4, now);
    Check("a calendar cell carries the day's total",
        Near(april.Single(d => d.Date == new DateOnly(2026, 4, 14)).Total, 2));

    // An entry that recorded nothing is still history: it holds its row and
    // still resets the interval goal, but contributes nothing to a total. The
    // average must therefore be zero rather than "no answer" — that guard asks
    // whether anything was ever logged, which is a question about rows.
    var zeros = new List<TrackerLog> { At(when[0], 0), At(when[1], 0) };
    Check("an all-zero history still has an average",
        TrackerStats.AveragePerDay(zeros, StatWindow.AllTime, now) is not null);
    Check("and that average is zero",
        Near(TrackerStats.AveragePerDay(zeros, StatWindow.AllTime, now), 0));
    Check("a zero entry still counts as history for the interval goal",
        TrackerStats.SinceLast(zeros, now) is not null);
    Check("but contributes nothing to a total",
        TrackerStats.Total(zeros, StatWindow.AllTime, now) == 0);
}

// ---- How a goal is judged ----
{
    var noon = When(2026, 4, 15, 12, 0);
    GoalResult Judge(double total, double target, GoalComparison how, string measure = "total:today") =>
        GoalEvaluator.Evaluate(
            new TrackerItem { Goals = [new CardGoal { Measure = measure, Target = target, Compare = GoalComparisons.Format(how) }] },
            [], noon, new Dictionary<string, double> { [measure] = total }).Goals.Single();

    // Met and exceeded are separate questions: short of a figure is not past it.
    Check("at least: under the figure is not met", !Judge(1, 2, GoalComparison.AtLeast).Met);
    Check("at least: exactly the figure is met", Judge(2, 2, GoalComparison.AtLeast) is { Met: true, Celebrates: true });
    Check("at least: over the figure is met", Judge(3, 2, GoalComparison.AtLeast).Met);
    Check("at least: can never be exceeded, it has no ceiling",
        !Judge(1, 2, GoalComparison.AtLeast).Exceeded && !Judge(1000, 2, GoalComparison.AtLeast).Exceeded);

    // A limit is met while it holds, but never celebrated: nothing has been
    // achieved by not having done something yet.
    Check("at most: under the figure is met, quietly",
        Judge(1, 2, GoalComparison.AtMost) is { Met: true, Exceeded: false, Celebrates: false });
    Check("at most: exactly the figure is still within",
        Judge(2, 2, GoalComparison.AtMost) is { Met: true, Exceeded: false });
    Check("at most: past the figure is exceeded",
        Judge(2.01, 2, GoalComparison.AtMost) is { Met: false, Exceeded: true });
    Check("under: just below the figure is met, quietly",
        Judge(1.99, 2, GoalComparison.Under) is { Met: true, Exceeded: false, Celebrates: false });
    Check("under: landing on the figure is already too much",
        Judge(2, 2, GoalComparison.Under) is { Met: false, Exceeded: true });

    Check("exactly: short of the figure is not met",
        Judge(1, 2, GoalComparison.Exactly) is { Met: false, Exceeded: false });
    Check("exactly: on the figure is met", Judge(2, 2, GoalComparison.Exactly) is { Met: true, Celebrates: true });
    Check("exactly: past the figure is an overshoot",
        Judge(3, 2, GoalComparison.Exactly) is { Met: false, Exceeded: true });

    // The float trap: three entries of 0.1 sum to 0.30000000000000004, so an
    // unrounded comparison would call "at most 0.3" broken on a card saying 0.3.
    var noisy = 0.1 + 0.1 + 0.1;
    Check("the fixture really is noisy", noisy != 0.3, noisy.ToString("R"));
    Check("float noise does not break a limit", Judge(noisy, 0.3, GoalComparison.AtMost).Met);
    Check("float noise still satisfies an exact goal", Judge(noisy, 0.3, GoalComparison.Exactly).Met);
    Check("nor puts a figure over an exact goal", !Judge(noisy, 0.3, GoalComparison.Exactly).Exceeded);
    Check("a difference too small to print does not break a limit",
        Judge(2.001, 2, GoalComparison.AtMost).Met);

    // An average is drawn to one decimal, so it is judged at one.
    Check("an average is judged as drawn: 1.96 reads 2.0, which is not under 2",
        !Judge(1.96, 2, GoalComparison.Under, "average:7").Met);
    Check("and 1.94 reads 1.9, which is", Judge(1.94, 2, GoalComparison.Under, "average:7").Met);
    Check("a total of 1.96 is under 2", Judge(1.96, 2, GoalComparison.Under).Met);

    foreach (var c in Enum.GetValues<GoalComparison>())
        Check($"{c} round trips", GoalComparisons.Parse(GoalComparisons.Format(c)) == c);
    Check("case and spacing are forgiven", GoalComparisons.Parse("  ATMOST ") == GoalComparison.AtMost);
    Check("a hyphenated spelling is read too", GoalComparisons.Parse("at-most") == GoalComparison.AtMost);
    Check("an unknown, missing or blank word reads as at least",
        new[] { "sideways", null, "" }.All(w => GoalComparisons.Parse(w) == GoalComparison.AtLeast));
}

// ---- Goals: stored, and moved across from the old boxes ----
{
    TrackerItem Load(string item) => JsonSerializer.Deserialize<TrackerData>(
        $"{{\"v\":5,\"items\":[{{\"id\":\"a\",\"name\":\"X\"{item}}}]}}")!.Normalize().Items[0];
    string Save(TrackerItem item) => JsonSerializer.Serialize(item, VaultFileIo.Json);

    var both = Load(""","goal":90,"dailyGoal":8,"dailyGoalKind":"atMost" """);
    Check("both old goals move across, switched on",
        both.Goals is [{ Measure: "sinceLast", Target: 90, On: true, Comparison: GoalComparison.AtLeast },
            { Measure: "total:today", Target: 8, On: true, Comparison: GoalComparison.AtMost }]);
    Check("an interval alone moves alone",
        Load(""","goal":60,"dailyGoal":0,"dailyGoalKind":"atLeast" """).Goals is [{ Measure: "sinceLast" }]);
    Check("a daily goal alone moves alone",
        Load(""","goal":0,"dailyGoal":3""").Goals is [{ Measure: "total:today" }]);
    Check("two zeros are no goals", Load(""","goal":0,"dailyGoal":0""").Goals is null);

    var saved = Save(both);
    Check("the old fields are not written again",
        !saved.Contains("\"goal\"") && !saved.Contains("dailyGoal"), saved);
    both.Goals!.RemoveAt(0);
    Check("so a goal removed after moving stays removed",
        JsonSerializer.Deserialize<TrackerData>($"{{\"items\":[{Save(both)}]}}")!.Normalize()
            .Items[0].Goals is [{ Measure: "total:today" }]);
    Check("goals already on the cards win over old fields",
        Load(""","goal":90,"goals":[{"measure":"midnight:usual","compare":"under","target":9}]""")
            .Goals is [{ Measure: "midnight:usual", Target: 9, On: true, Pulse: true }]);

    var fresh = TrackerData.CreateDefault().Normalize().Items[0];
    Check("a new item has no goals", fresh.Goals is null);
    Check("and writes nothing about them", !Save(fresh).Contains("oal"), Save(fresh));

    var junk = Load("""
        ,"goalMatch":" ANY ","goals":[null,{"target":1},{"measure":"total:today"},
        {"measure":"total:7","target":-1},{"measure":"total:14","target":4,"on":false,"pulse":false},
        {"measure":"total:14","target":5},{"measure":"midnight:pace","target":9,"compare":"exactly"},
        {"measure":"sinceLast","target":0},{"measure":"average:7","target":1e30},{"measure":"future","target":1}]
        """);
    Check("junk goals are dropped and the rest settled",
        junk.Goals is [{ Measure: "total:14", Target: 4, On: false, Pulse: false },
            { Measure: "midnight:pace", Compare: "atLeast" },
            { Measure: "average:7", Target: TrackerData.MaxAmount }, { Measure: "future" }],
        Save(junk));
    Check("the any switch is settled to its spelling", junk.GoalMatch == "any");
    Check("a number this build does not know is kept but not counted",
        GoalEvaluator.Evaluate(new TrackerItem { Goals = [new CardGoal { Measure = "future", Target = 1 }] },
            [], When(2026, 4, 15, 12, 0)).Outlook == GoalOutlook.NoGoals);
    Check("a goal of zero for a total is a real goal",
        Load(""","goals":[{"measure":"total:today","compare":"atMost","target":0}]""").Goals?.Count == 1);
    Check("every measure key is distinct",
        GoalMeasure.All.Select(m => m.Key).Distinct().Count() == GoalMeasure.All.Count);
}

// ---- Goals together, and how long until they are met ----
{
    TrackerLog At(DateTimeOffset at) => new() { ItemId = "x", Timestamp = at };
    // A usual day is one entry an hour from 8am to 9pm: fourteen.
    var history = Enumerable.Range(1, 14)
        .SelectMany(d => Enumerable.Range(8, 14).Select(h => At(When(2026, 4, d, h, 0)))).ToList();
    List<TrackerLog> Today(params DateTimeOffset[] at) => history.Concat(at.Select(At)).ToList();
    CardGoal Goal(string measure, string compare, double target) =>
        new() { Measure = measure, Compare = compare, Target = target };
    GoalSummary Ask(List<TrackerLog> logs, DateTimeOffset now, bool any, params CardGoal[] goals) =>
        GoalEvaluator.Evaluate(new TrackerItem { Goals = goals.ToList(), GoalMatch = GoalMatches.Format(any) }, logs, now);

    var twoPm = When(2026, 4, 15, 14, 0);

    // The goal this was built for. At 2pm with nothing logged the usual rest
    // of the day is 8, so the card reads 8; logging one takes it to 9.
    var under9 = Goal("midnight:usual", "under", 9);
    Check("a forecast of 8 is under 9",
        Ask(Today(), twoPm, false, under9) is { Satisfied: true, Celebrates: true, Remaining: { Ticks: 0 } });
    var over = Ask(Today(twoPm), twoPm, false, under9);
    Check("logging one takes it to 9, which is not met", !over.Satisfied && over.Met == 0);
    Check("and is something to wait for, not a limit broken",
        over.Outlook == GoalOutlook.Waiting && !over.Goals[0].Exceeded);

    foreach (var method in new[] { ProjectionMethod.UsualDay, ProjectionMethod.AtThisRate })
    {
        var logs = Today(twoPm.AddMinutes(-90), twoPm.AddMinutes(-40), twoPm);
        var goal = Goal(GoalMeasure.MidnightKey(method), "under", 9);
        var wait = Ask(logs, twoPm, false, goal);
        Check($"the wait is right to the second ({method})",
            wait.Remaining is { } left && left > TimeSpan.Zero
            && Ask(logs, twoPm + left, false, goal).Satisfied
            && !Ask(logs, twoPm + left - TimeSpan.FromSeconds(1), false, goal).Satisfied,
            wait.Remaining?.ToString());
        Check($"and agrees with the forecast the card shows ({method})",
            TrackerStats.ProjectedByMidnight(logs, twoPm + wait.Remaining!.Value, method) < 9
            && TrackerStats.ProjectedByMidnight(logs, twoPm, method) >= 9);
    }

    var nine = Today(Enumerable.Range(0, 9).Select(i => twoPm.AddMinutes(-i)).ToArray());
    Check("nine already logged cannot be under 9 today",
        Ask(nine, twoPm, false, under9) is { Outlook: GoalOutlook.NotToday, Remaining: null });
    Check("without history there is no forecast to meet",
        Ask([At(twoPm)], twoPm, false, under9) is { Satisfied: false, Outlook: GoalOutlook.NotToday });

    // The interval goal, as the old box had it.
    var threeHours = Goal("sinceLast", "atLeast", 180);
    var logged = Today(twoPm.AddMinutes(-150));
    Check("an interval counts down from the last entry",
        Ask(logged, twoPm, false, threeHours).Remaining == TimeSpan.FromMinutes(30));
    Check("and is met once it has passed", Ask(logged, twoPm.AddMinutes(30), false, threeHours).Satisfied);
    Check("overdue is zero, not negative",
        Ask(logged, twoPm.AddHours(5), false, threeHours).Remaining == TimeSpan.Zero);
    Check("with nothing logged the whole interval remains",
        Ask([], twoPm, false, threeHours) is { Satisfied: false } none && none.Remaining == TimeSpan.FromHours(3));
    Check("an interval may run past midnight",
        Ask(Today(When(2026, 4, 15, 23, 0)), When(2026, 4, 15, 23, 0), false, threeHours).Remaining
            == TimeSpan.FromHours(3));

    // Together.
    var atMost8 = Goal("total:today", "atMost", 8);
    var atLeast2 = Goal("total:today", "atLeast", 2);
    Check("all: one of two is not enough",
        Ask(logged, twoPm, false, threeHours, atMost8) is { Satisfied: false, Met: 1, Count: 2 });
    Check("any: one of two is", Ask(logged, twoPm, true, threeHours, atMost8) is { Satisfied: true, Met: 1 });
    Check("but a limit merely holding is nothing to celebrate",
        !Ask(logged, twoPm, true, threeHours, atMost8).Celebrates);
    Check("all: the wait is for the last of them",
        Ask(Today(twoPm), twoPm, false, threeHours, under9).Remaining == TimeSpan.FromHours(3));
    Check("any: the wait is for the first",
        Ask(Today(twoPm), twoPm, true, threeHours, under9).Remaining is { } soon && soon < TimeSpan.FromHours(1));
    Check("a goal that needs entries is not something to wait for",
        Ask(logged, twoPm, false, atLeast2) is { Outlook: GoalOutlook.NeedsEntries, Remaining: null });
    Check("nor is it when an interval is running too",
        Ask(logged, twoPm, false, atLeast2, threeHours) is { Outlook: GoalOutlook.NeedsEntries, Remaining: null });
    Check("all: a limit already broken rules out today",
        Ask(nine, twoPm, false, atMost8, threeHours).Outlook == GoalOutlook.NotToday);
    var elevenPm = When(2026, 4, 15, 23, 0);
    Check("all: today's goals are not carried past midnight to meet an interval",
        Ask(Today(elevenPm), elevenPm, false, atMost8, threeHours).Outlook == GoalOutlook.NotToday);
    Check("ruled out, the timer still says what is left of it, apart from the wait",
        Ask(Today(elevenPm), elevenPm, false, atMost8, threeHours)
            is { Remaining: null, WaitAnyway: { TotalHours: 3 } });
    Check("with no timer running, a broken daily limit waits for midnight",
        Ask(nine, twoPm, false, atLeast2, atMost8)
            is { Remaining: null, WaitAnyway: { TotalHours: 10 }, OutOfReach: [{ Key: "total:today" }] });
    Check("so does an exact total gone past",
        Ask(nine, twoPm, false, Goal("total:today", "exactly", 8)).WaitAnyway == TimeSpan.FromHours(10));
    Check("a timer already up does not hide that wait",
        Ask(nine, When(2026, 4, 15, 18, 0), false, atMost8, threeHours).WaitAnyway == TimeSpan.FromHours(6));
    // As if today went on. 8.11 falls to 8 by midnight and below it once the
    // usual hours come round again, here from 8am: not back up to a fresh 14.
    var eight = Today(Enumerable.Range(0, 8).Select(i => twoPm.AddMinutes(-i)).ToArray());
    var under8 = Goal("midnight:usual", "under", 8);
    bool About(TimeSpan? got, DateTimeOffset from, DateTimeOffset expected) =>
        got is { } g && from + g > expected && from + g < expected.AddMinutes(1);
    var late = When(2026, 4, 15, 20, 50);
    var eightWait = Ask(eight, late, false, under8).WaitAnyway;
    Check("a forecast stuck at its limit is followed past midnight",
        About(eightWait, late, When(2026, 4, 16, 8, 0)), eightWait?.ToString());
    var nineWait = Ask(nine, late, false, under8).WaitAnyway;
    Check("one more logged is one more usual hour to wait",
        About(nineWait, late, When(2026, 4, 16, 9, 0)), nineWait?.ToString());
    Check("and it is the same moment whenever it is asked",
        twoPm + Ask(nine, twoPm, false, under8).WaitAnyway == late + nineWait);
    Check("all: a total's midnight and a forecast wait for the later",
        Ask(nine, late, false, under8, atMost8).WaitAnyway == nineWait);
    var paceWait = Ask(nine, late, false, Goal("midnight:pace", "under", 8)).WaitAnyway;
    Check("the pace forecast is followed past midnight too",
        paceWait > When(2026, 4, 16, 8, 0) - late && paceWait < TimeSpan.FromDays(1), paceWait?.ToString());
    Check("any: the first of them to have room",
        Ask(nine, twoPm, true, Goal("midnight:usual", "under", 8), atMost8).WaitAnyway == TimeSpan.FromHours(10));
    Check("a limit that can never hold promises no wait, and ends",
        Ask(nine, twoPm, false, Goal("total:today", "under", 0)) is { WaitAnyway: null, OutOfReach.Count: 1 });
    Check("nor does a rolling one, which has no moment it starts over",
        Ask(nine, twoPm, false, Goal("total:7", "atMost", 1)) is { WaitAnyway: null, OutOfReach.Count: 1 });

    // At least 10 holds now but will have lapsed before three hours are up.
    var lapsing = Today(twoPm, twoPm, twoPm);
    var atLeast10 = Goal("midnight:usual", "atLeast", 10);
    Check("the fixture's forecast is met now", Ask(lapsing, twoPm, false, atLeast10).Satisfied);
    Check("a goal that lapses while waiting is not promised",
        Ask(lapsing, twoPm, false, atLeast10, threeHours).Remaining is null);

    Check("the tray says goal met, or how long, or nothing",
        TrayController.DescribeRemaining(Ask(Today(), twoPm, false, under9).Remaining) == "goal met"
        && TrayController.DescribeRemaining(TimeSpan.FromMinutes(43.2)) == "44m left"
        && TrayController.DescribeRemaining(Ask(nine, twoPm, false, under9).Remaining) is null);

    var off = Goal("total:today", "atLeast", 100);
    off.On = false;
    Check("a goal switched off does not count",
        Ask(Today(), twoPm, false, under9, off) is { Satisfied: true, Count: 1 });
    Check("and only goals switched off is no goals",
        Ask(Today(), twoPm, false, off) is { Outlook: GoalOutlook.NoGoals, Remaining: null });

    var unseen = Goal("midnight:usual", "under", 9);
    unseen.Hidden = true;
    Check("a goal hidden on its card counts exactly as before",
        Ask(Today(), twoPm, false, unseen) is { Satisfied: true, Count: 1 });
    Check("and only a hidden one says so in the file",
        System.Text.Json.JsonSerializer.Serialize(unseen).Contains("\"hidden\":true")
        && !System.Text.Json.JsonSerializer.Serialize(under9).Contains("hidden"));

    var hidden = new TrackerItem { Goals = [under9], HiddenCards = ["projection"] };
    Check("a goal on a hidden card still counts", GoalEvaluator.Evaluate(hidden, Today(), twoPm).Count == 1);

    var overdue = Ask([At(twoPm.AddDays(-4))], twoPm, false, Goal("sinceLast", "atMost", 3 * 24 * 60));
    Check("too long since the last entry is over its limit, and logging fixes it",
        overdue.Goals[0].Exceeded && overdue.Outlook == GoalOutlook.NeedsEntries);
}

// ---- Checklists as goals ----
{
    var noon = When(2026, 4, 15, 12, 0);
    TrackerLog At(DateTimeOffset at, bool known = true) =>
        new() { ItemId = "x", Timestamp = at, TimeKnown = known ? null : false };
    Checklist List(ChecklistGoal? goal, params DateTimeOffset?[] ticks) => new()
    {
        Goal = goal, Items = ticks.Select(t => new ChecklistItem { Text = "a", Done = t }).ToList(),
    };
    Checklist Todo(ChecklistGoal? goal, params DateTimeOffset?[] ticks)
    {
        var list = List(goal, ticks);
        list.IsTodo = true;
        return list;
    }
    ChecklistState State(Checklist list, DateTimeOffset now, params TrackerLog[] logs) => ChecklistState.At(list, logs, now);
    GoalSummary Ask(DateTimeOffset now, bool any, CardGoal[] goals, Checklist[] lists, params TrackerLog[] logs) =>
        GoalEvaluator.Evaluate(new TrackerItem
        {
            Goals = goals.ToList(), GoalMatch = GoalMatches.Format(any), Checklists = lists.ToList(),
        }, logs, now);
    ChecklistGoal Today() => new();
    ChecklistGoal By(int hour, bool late = false) => new() { When = "time", By = hour * 60, LateCounts = late };
    ChecklistGoal Before(int logs, DateTimeOffset? from = null, bool late = false) =>
        new() { When = "logs", Logs = logs, LogsFrom = from, LateCounts = late };

    // Everything ticked is one goal met; anything less is nothing.
    var ten = When(2026, 4, 15, 10, 0);
    var partial = List(Today(), ten, null);
    var full = List(Today(), ten, ten);
    var met = new CardGoal { Measure = "total:today", Compare = "atLeast", Target = 1 };
    var unmet = new CardGoal { Measure = "total:today", Compare = "atLeast", Target = 9 };
    Check("part of a checklist is not met, under any or all",
        Ask(noon, true, [], [partial]) is { Satisfied: false, Met: 0, Count: 1, Outlook: GoalOutlook.NeedsChecklist }
        && !Ask(noon, false, [], [partial]).Satisfied);
    Check("all of it is one goal met, and worth a pulse",
        Ask(noon, false, [], [full]) is { Satisfied: true, Met: 1, Count: 1, Celebrates: true });
    Check("any: a finished checklist is enough", Ask(noon, true, [unmet], [full]) is { Satisfied: true, Met: 1, Count: 2 });
    Check("any: so is another goal, without it", Ask(noon, true, [met], [partial], At(ten)).Satisfied);
    Check("all: the checklist is needed too",
        Ask(noon, false, [met], [partial], At(ten)) is { Satisfied: false, Met: 1, Outlook: GoalOutlook.NeedsChecklist });
    Check("all: entries still to log are named first",
        Ask(noon, false, [unmet], [partial]).Outlook == GoalOutlook.NeedsEntries);
    Check("two checklists are two goals", Ask(noon, false, [], [full, partial]) is { Met: 1, Count: 2 });
    var noGoal = List(null, ten);
    var off = List(new ChecklistGoal { On = false }, ten);
    Check("a checklist without a goal, or with it off, does not count",
        Ask(noon, false, [], [noGoal, off]).Outlook == GoalOutlook.NoGoals);

    // Nothing on it is nothing left to do.
    foreach (var any in new[] { true, false })
        Check($"an empty checklist is met, quietly (any: {any})",
            Ask(noon, any, [], [List(By(9))]) is { Satisfied: true, Celebrates: false });
    Check("and never late or missed", State(List(By(9)), noon) is { Met: true, Missed: false, Late: false });

    // By a time.
    var nine = When(2026, 4, 15, 9, 0);
    Check("finished on the stroke is in time", State(List(By(9), nine), noon) is { Met: true, Missed: false });
    Check("a second after is missed", State(List(By(9), nine.AddSeconds(1)), noon) is { Met: false, Missed: true });
    Check("the last tick is the one that counts", State(List(By(9), ten, nine), noon).Missed);
    Check("unfinished before the time is just not met",
        State(List(By(9), [null]), nine) is { Met: false, Missed: false, Late: false });
    Check("unfinished after it is missed", State(List(By(9), [null]), nine.AddSeconds(1)).Missed);
    Check("or only late, where late counts",
        State(List(By(9, late: true), [null]), noon) is { Met: false, Missed: false, Late: true });
    Check("and finishing late then meets it",
        State(List(By(9, late: true), ten), noon) is { Met: true, Late: false, Celebrates: true });
    Check("all: a missed checklist rules out today",
        Ask(noon, false, [], [List(By(9), [null])]).Outlook == GoalOutlook.NotToday);
    Check("a late one does not",
        Ask(noon, false, [], [List(By(9, late: true), [null])]).Outlook == GoalOutlook.NeedsChecklist);

    // Before so many entries.
    var three = List(Before(3), [null]);
    var eleven = When(2026, 4, 15, 11, 0);
    Check("the count is whole to begin with", State(three, noon) is { LogsLeft: 3, Missed: false });
    Check("each entry takes one off",
        State(three, noon, At(nine)).LogsLeft == 2 && State(three, noon, At(nine), At(ten)) is { LogsLeft: 1, Missed: false });
    Check("the third entry misses it", State(three, noon, At(nine), At(ten), At(eleven)) is { LogsLeft: 0, Missed: true });
    Check("undoing that entry gives it back", State(three, noon, At(nine), At(ten)) is { LogsLeft: 1, Missed: false });
    Check("finished before the third entry stays met after it",
        State(List(Before(3), ten), noon, At(nine), At(ten), At(eleven), At(eleven)).Met);
    Check("finished after it is missed",
        State(List(Before(3), eleven.AddSeconds(1)), noon, At(nine), At(ten), At(eleven)).Missed);
    Check("unless late counts",
        State(List(Before(3, late: true), eleven.AddSeconds(1)), noon, At(nine), At(ten), At(eleven)).Met);
    Check("an entry whose time is unknown is not counted",
        State(three, noon, At(nine), At(ten, known: false)).LogsLeft == 2);
    Check("a routine's count starts over at midnight",
        State(three, noon.AddDays(1), At(nine), At(ten), At(eleven)) is { LogsLeft: 3, Missed: false });
    var setAtTen = List(Before(1, ten), [null]);
    Check("entries logged before the count was set do not use it up",
        State(setAtTen, noon, At(nine), At(ten)) is { LogsLeft: 1, Missed: false }
        && State(setAtTen, noon, At(nine), At(eleven)).Missed);
    Check("and the next day counts from midnight",
        State(setAtTen, noon.AddDays(1), At(eleven), At(nine.AddDays(1))) is { LogsLeft: 0, Missed: true });
    var yesterday = nine.AddDays(-1);
    var todo = Todo(Before(3, yesterday), [null]);
    Check("a to-do's runs on across days, from when it was set",
        State(todo, noon, At(yesterday.AddHours(-1)), At(yesterday.AddHours(1)), At(nine)).LogsLeft == 1);

    // Midnight.
    Check("a routine finished yesterday is unticked today",
        State(List(Today(), yesterday, yesterday), noon) is { Ticked: 0, Met: false });
    Check("and drawn that way too, as a to-do's is not",
        !List(Today(), yesterday).TallyAt(new ChecklistItem { Done = yesterday }, noon).Ticked
        && Todo(Today(), yesterday).TallyAt(new ChecklistItem { Done = yesterday }, noon).Ticked);
    Check("a to-do finished yesterday is still met, without pulsing again",
        State(Todo(Today(), yesterday), noon) is { Ticked: 1, Met: true, Celebrates: false });
    Check("even one finished late yesterday",
        State(Todo(By(8), yesterday), yesterday.AddHours(1)).Missed && State(Todo(By(8), yesterday), noon).Met);

    // At intervals, on a clock that runs from when the goal was turned on.
    ChecklistGoal Every(int minutes, DateTimeOffset from, bool late = false) =>
        new() { When = "interval", Every = minutes, EveryFrom = from, LateCounts = late };
    string Tally(Checklist list, DateTimeOffset now, int item = 0)
    {
        var tally = list.TallyAt(list.Items[item], now);
        return $"{tally.MetShown}/{tally.LateShown}/{tally.Unmet}";
    }
    var inTime = List(Every(120, nine), ten, ten);
    Check("at intervals: finished in time is met until the next one starts, not later",
        State(inTime, eleven.AddSeconds(-1)) is { Met: true, MetLate: false, Celebrates: true }
        && State(inTime, eleven) is { Met: false, Ticked: 0, Late: false } fresh
        && fresh.Round!.Start == eleven && fresh.Round.End == eleven.AddHours(2));
    Check("a tick is counted as met when it is made, and once",
        Tally(inTime, ten) == "1/0/0" && Tally(inTime, eleven) == "1/0/0");
    var half = List(Every(120, nine), ten, null);
    Check("unfinished within the first is just not met",
        State(half, eleven.AddSeconds(-1)) is { Met: false, Late: false, Ticked: 1 } && Tally(half, eleven.AddSeconds(-1), 1) == "0/0/0");
    Check("gone by, all of it clears, and each line is counted for itself",
        State(half, eleven) is { Met: false, Late: false, Missed: false, Ticked: 0 }
        && Tally(half, eleven) == "1/0/0" && Tally(half, eleven, 1) == "0/0/1");
    Check("every one that goes by is counted, with the app closed or not",
        Tally(List(Every(60, nine), [null]), noon.AddMinutes(30)) == "0/0/3"
        && Tally(List(Every(60, nine), ten.AddMinutes(-30)), noon.AddMinutes(30)) == "1/0/2");

    var lately = List(Every(120, nine, late: true), ten, null);
    Check("where late counts, only the line left over is late, and counted as nothing yet",
        State(lately, eleven) is { Met: false, Late: true, Ticked: 0 }
        && Tally(lately, eleven) == "1/0/0" && Tally(lately, eleven, 1) == "0/0/0" && lately.TallyAt(lately.Items[1], eleven).Owed);
    Check("left undone for another, it becomes not met",
        Tally(lately, eleven.AddMinutes(120), 1) == "0/0/1" && Tally(lately, eleven.AddMinutes(120)) == "1/0/0"
        && Tally(lately, eleven.AddMinutes(360), 1) == "0/0/3");
    var tickedAt = eleven.AddMinutes(5);
    lately.Settle(tickedAt);
    Check("settling changes nothing that shows",
        State(lately, tickedAt) is { Late: true, Ticked: 0 }
        && Tally(lately, tickedAt) == "1/0/0" && Tally(lately, eleven.AddMinutes(120), 1) == "0/0/1");
    lately.Items[1].Done = tickedAt;
    Check("a late tick counts as late when it is made",
        State(lately, tickedAt) is { Late: false, Met: false, Ticked: 1 } && Tally(lately, tickedAt, 1) == "0/1/0");
    Check("and clears by itself two seconds later, counted once and no longer late",
        State(lately, tickedAt.AddSeconds(1.9)).Ticked == 1
        && State(lately, tickedAt.AddSeconds(2)) is { Late: false, Ticked: 0 } && Tally(lately, tickedAt.AddSeconds(2), 1) == "0/1/0");
    Check("the interval running is still to be done, and can be missed",
        Tally(lately, eleven.AddMinutes(120), 1) == "0/1/0" && State(lately, eleven.AddMinutes(120)).Late
        && Tally(lately, eleven.AddMinutes(240), 1) == "0/1/1");
    lately.Items[0].Done = tickedAt.AddSeconds(1);
    Check("all ticked, one of them late, is met without a pulse while that shows",
        State(lately, tickedAt.AddSeconds(1)) is { Met: true, MetLate: true, Celebrates: false }
        && !State(lately, tickedAt.AddSeconds(2)).Met);
    lately.Settle(tickedAt.AddMinutes(1));
    lately.Items[1].Done = tickedAt.AddMinutes(1);
    Check("ticked again, it is met in time, until the next one",
        State(lately, eleven.AddMinutes(119)) is { Met: true, MetLate: false, Celebrates: true }
        && Tally(lately, eleven.AddMinutes(120)) == "2/0/0" && Tally(lately, eleven.AddMinutes(120), 1) == "1/1/0"
        && State(lately, eleven.AddMinutes(120)) is { Met: false, Late: false, Ticked: 0 });

    var overnight = List(Every(120, When(2026, 4, 15, 23, 0)), When(2026, 4, 15, 23, 30));
    Check("midnight does not end one, or pulse it again",
        State(overnight, When(2026, 4, 16, 0, 59)) is { Met: true, Celebrates: false }
        && !State(overnight, When(2026, 4, 16, 1, 0)).Met);
    var stopped = Every(60, nine);
    stopped.On = false;
    Check("switched off, it stands still and misses nothing",
        State(List(stopped, ten, null), noon.AddDays(2)) is { Ticked: 1, Late: false }
        && Tally(List(stopped, ten, null), noon.AddDays(2), 1) == "0/0/0");
    Check("an empty one is simply met", State(List(Every(60, nine)), noon) is { Met: true, MetLate: false, Late: false });
    Check("one gone by can still be met today",
        Ask(noon, false, [], [List(Every(60, nine), [null])]).Outlook == GoalOutlook.NeedsChecklist);
    var twoHours = new CardGoal { Measure = "sinceLast", Compare = "atLeast", Target = 120 };
    Check("a wait is still counted down when the interval's ticks will clear before it is over",
        Ask(noon, false, [twoHours], [List(Every(210, nine), nine)], At(eleven)) is { Outlook: GoalOutlook.Waiting } waiting
        && waiting.Remaining == TimeSpan.FromHours(1));

    // With a wait, which may run past midnight.
    var gap = new CardGoal { Measure = "sinceLast", Compare = "atLeast", Target = 180 };
    var late = When(2026, 4, 15, 22, 0);
    Check("a finished checklist leaves the wait as it was",
        Ask(noon, false, [gap], [full], At(noon)).Remaining == TimeSpan.FromHours(3));
    Check("and so does an unfinished one: the time comes first",
        Ask(noon, false, [gap], [partial], At(noon)) is { Outlook: GoalOutlook.Waiting } first && first.Remaining == TimeSpan.FromHours(3));
    Check("even one that was missed",
        Ask(noon, false, [gap], [List(By(9), [null])], At(noon)).Remaining == TimeSpan.FromHours(3));
    Check("once the time is up, the checklist is what is left",
        Ask(noon.AddHours(3), false, [gap], [partial], At(noon)) is { Remaining: null, Outlook: GoalOutlook.NeedsChecklist });
    Check("a wait past midnight is counted down though the routine will clear",
        Ask(late, false, [gap], [full], At(late)).Remaining == TimeSpan.FromHours(3));
    Check("and a to-do changes nothing either", Ask(late, false, [gap], [Todo(Today(), ten)], At(late)).Remaining == TimeSpan.FromHours(3));

    var hidden = new TrackerItem { Checklists = [partial], HiddenCards = [partial.CardKey] };
    Check("a hidden checklist still counts", GoalEvaluator.Evaluate(hidden, [], noon).Count == 1);

    // Stored.
    TrackerItem Load(string item) => JsonSerializer.Deserialize<TrackerData>(
        $"{{\"v\":5,\"items\":[{{\"id\":\"a\",\"name\":\"X\"{item}}}]}}")!.Normalize().Items[0];
    string Save(TrackerItem item) => JsonSerializer.Serialize(item, VaultFileIo.Json);
    ChecklistGoal Reload(Checklist list) =>
        Load($",\"checklists\":{JsonSerializer.Serialize(new[] { list }, VaultFileIo.Json)}").Checklists![0].Goal!;
    Check("an interval comes back as it was saved, within a week",
        Reload(List(Every(90, ten), ten)) is { Deadline: ChecklistDeadline.Interval, Every: 90 } saved && saved.EveryFrom == ten
        && Reload(List(Every(999999, ten), ten)).Every == ChecklistGoal.MaxEvery && Reload(List(Every(-5, ten), ten)).Every == 1);
    Check("without a figure, or on a to-do, it is not one",
        Reload(List(new ChecklistGoal { When = "interval", EveryFrom = ten }, ten)).Deadline == ChecklistDeadline.Today
        && Reload(Todo(Every(90, ten), ten)).Deadline == ChecklistDeadline.Today);
    Check("an item without checklists writes nothing about them", !Save(Load("")).Contains("checklist"));
    var kept = Load($",\"checklists\":{JsonSerializer.Serialize(new[] { Todo(Before(3, yesterday, late: true), ten, null) }, VaultFileIo.Json)}");
    Check("a checklist comes back as it was saved",
        kept.Checklists is [{ IsTodo: true, Items.Count: 2, Goal: { Logs: 3, LateCounts: true, On: true, Pulse: true } goal } list]
        && goal.LogsFrom == yesterday && list.Items[0].Done == ten && list.Items[1].Done is null, Save(kept));
    var junk = Load("""
        ,"checklists":[null,{"id":"d","name":" ","kind":"future","items":[null,{"text":" "},{"id":"i","text":" a\nb "},{"id":"i","text":"c"}],
        "goal":{"when":"time","by":99999}},{"id":"d","items":null,"goal":{"when":"logs"}}]
        """);
    Check("damaged checklists are repaired",
        junk.Checklists is [{ Name: "Routine", Kind: null, Items: [{ Text: "a b" }, { Text: "c" }], Goal.By: 1439 },
            { Items.Count: 0, Goal.When: null }]
        && junk.Checklists[0].Id != junk.Checklists[1].Id
        && junk.Checklists[0].Items[0].Id != junk.Checklists[0].Items[1].Id, Save(junk));
}

// ---- Tracker statistics ----
{
    // A fixed history with answers worked out by hand. "Now" is Wednesday
    // 2026-04-15 at 12:00. Entries are placed either side of the rolling
    // boundaries on purpose.
    var now = When(2026, 4, 15, 12, 0);

    TrackerLog At(DateTimeOffset at) => new() { ItemId = "x", Timestamp = at };

    var logs = new List<TrackerLog>
    {
        At(When(2026, 4, 15, 9, 0)),    // today
        At(When(2026, 4, 15, 9, 30)),   // today
        At(When(2026, 4, 15, 0, 30)),   // today, but > 12h ago
        At(When(2026, 4, 14, 23, 0)),   // yesterday, 13h ago
        At(When(2026, 4, 9, 8, 0)),     // 6 days ago (Thursday)

        // The entry that tells the two definitions apart. A 7-day roll reaches
        // back to 04-08 12:00, so this is inside it; the calendar reading the
        // HTML tracker used covered whole days from 04-09, so it is outside
        // that. Without an entry in this gap, both definitions agree on every
        // count here and the tests cannot tell which one is implemented.
        At(When(2026, 4, 8, 18, 0)),    // 162h ago (Wednesday)

        At(When(2026, 4, 8, 8, 0)),     // 172h ago — outside a 7-day roll
        At(When(2026, 4, 1, 8, 0)),     // 340h ago — outside a 14-day roll
    };

    Check("today counts the calendar day, not the last 24 hours",
        TrackerStats.Total(logs, StatWindow.Today, now) == 3,
        TrackerStats.Total(logs, StatWindow.Today, now).ToString());

    // 168 hours back is 04-08 12:00. That takes in the 04-08 18:00 entry and
    // leaves out the 04-08 08:00 one — a calendar reading would exclude both,
    // so the answer here is 6 only if the window is genuinely measured in hours.
    Check("a 7-day window is 168 rolling hours, not seven calendar days",
        TrackerStats.Total(logs, StatWindow.Rolling(7), now) == 6,
        TrackerStats.Total(logs, StatWindow.Rolling(7), now).ToString());

    // 14 days is 336 hours; the 2026-04-01 08:00 entry is 340 back, so it falls
    // outside for the same reason. The 04-08 08:00 entry is inside this one.
    Check("a 14-day window reaches further back but is still 336 rolling hours",
        TrackerStats.Total(logs, StatWindow.Rolling(14), now) == 7,
        TrackerStats.Total(logs, StatWindow.Rolling(14), now).ToString());

    Check("all time counts everything, including entries no window reaches",
        TrackerStats.Total(logs, StatWindow.AllTime, now) == 8);

    // Stated directly, so the distinction survives a later refactor even if
    // every count above is renumbered: this entry is inside the window, and it
    // would not be under a whole-calendar-days reading.
    Check("an entry in the gap between the two definitions is counted",
        TrackerStats.InWindow(logs, StatWindow.Rolling(7), now)
            .Any(l => l.Timestamp == When(2026, 4, 8, 18, 0)));
    Check("and the entry just beyond the rolling boundary is not",
        !TrackerStats.InWindow(logs, StatWindow.Rolling(7), now)
            .Any(l => l.Timestamp == When(2026, 4, 8, 8, 0)));

    // The count and the average must describe the same set of entries. That
    // they did not is the bug this replaces.
    Check("count and average share one window definition",
        TrackerStats.Total(logs, StatWindow.Rolling(7), now)
        == TrackerStats.InWindow(logs, StatWindow.Rolling(7), now).Count());

    // 6 entries over the full 7 days of window — the first entry is 14 days
    // back, so the window is not trimmed.
    Check("a rolling average divides by the whole window when history covers it",
        Near(TrackerStats.AveragePerDay(logs, StatWindow.Rolling(7), now), 6 / 7.0),
        TrackerStats.AveragePerDay(logs, StatWindow.Rolling(7), now)?.ToString());

    // Quiet days count: 2026-04-02 through 04-07 have nothing logged, and they
    // still divide. 7 entries inside the window, over its full 14 days.
    Check("days with nothing logged still count toward the denominator",
        Near(TrackerStats.AveragePerDay(logs, StatWindow.Rolling(14), now), 7 / 14.0),
        TrackerStats.AveragePerDay(logs, StatWindow.Rolling(14), now)?.ToString());

    // A 30-day window starts before the tracker did, so it is trimmed back to
    // the first entry — 340 hours, a little over 14 days — rather than padded
    // with 16 days of prehistory that would halve the figure for a month.
    var historyDays = (now - When(2026, 4, 1, 8, 0)).TotalDays;
    Check("the denominator never reaches back before the first entry",
        Near(TrackerStats.AveragePerDay(logs, StatWindow.Rolling(30), now), 8 / historyDays),
        TrackerStats.AveragePerDay(logs, StatWindow.Rolling(30), now)?.ToString());

    // The proof that the trim happened at all: untrimmed it would divide by 30.
    Check("and a trimmed window is not the untrimmed one",
        !Near(TrackerStats.AveragePerDay(logs, StatWindow.Rolling(30), now), 8 / 30.0));

    // With the window trimmed to all of history, these are the same question.
    Check("the all-time average spans first entry to now",
        Near(TrackerStats.AveragePerDay(logs, StatWindow.AllTime, now), 8 / historyDays));
    Check("so a window longer than the history agrees with all time",
        TrackerStats.AveragePerDay(logs, StatWindow.Rolling(30), now)
        == TrackerStats.AveragePerDay(logs, StatWindow.AllTime, now));

    Check("today's average is just today's count",
        Near(TrackerStats.AveragePerDay(logs, StatWindow.Today, now), 3));

    Check("no entries means no average",
        TrackerStats.AveragePerDay(new List<TrackerLog>(), StatWindow.Rolling(7), now) is null);

    // Less than a day of history cannot divide by a fraction of a day, or one
    // entry ten minutes in reads as 144 a day.
    var fresh = new List<TrackerLog> { At(now.AddMinutes(-10)) };
    Check("history shorter than a day does not inflate the average",
        Near(TrackerStats.AveragePerDay(fresh, StatWindow.Rolling(7), now), 1),
        TrackerStats.AveragePerDay(fresh, StatWindow.Rolling(7), now)?.ToString());

    // ---- Since last ----
    Check("time since last uses the most recent entry",
        TrackerStats.SinceLast(logs, now) == TimeSpan.FromHours(2.5),
        TrackerStats.SinceLast(logs, now)?.ToString());

    Check("no entries means no elapsed time",
        TrackerStats.SinceLast(new List<TrackerLog>(), now) is null);

    // ---- Distribution ----
    var hourly = TrackerStats.HourlyDistribution(logs, StatWindow.AllTime, now);
    Check("hourly distribution has 24 buckets", hourly.Length == 24);
    Check("entries land in their own local hour",
        hourly[9] == 2 && hourly[8] == 3 && hourly[23] == 1 && hourly[18] == 1);
    Check("hourly buckets total the entry count", hourly.Sum() == logs.Count);

    Check("hourly distribution respects the window",
        TrackerStats.HourlyDistribution(logs, StatWindow.Today, now).Sum() == 3);

    // 2026-04-09 and 2026-04-02 are Thursdays; only the 9th has an entry.
    var thursday = TrackerStats.HourlyDistributionFor(logs, DayOfWeek.Thursday);
    Check("a weekday distribution counts only that weekday",
        thursday.Sum() == 1 && thursday[8] == 1);

    // 2026-04-01, 04-08 and 04-15 are all Wednesdays, so the inclusive range
    // from the first entry to today holds three of them. Six entries fall on
    // one: three on the 15th, two on the 8th, one on the 1st.
    Check("a weekday average divides by how many times that weekday came round",
        Near(TrackerStats.AverageFor(logs, DayOfWeek.Wednesday, now), 6 / 3.0),
        TrackerStats.AverageFor(logs, DayOfWeek.Wednesday, now)?.ToString());

    // Two Thursdays (2nd, 9th), one entry between them.
    Check("an empty occurrence of a weekday still divides",
        Near(TrackerStats.AverageFor(logs, DayOfWeek.Thursday, now), 1 / 2.0),
        TrackerStats.AverageFor(logs, DayOfWeek.Thursday, now)?.ToString());

    Check("a weekday never seen averages zero, not nothing",
        Near(TrackerStats.AverageFor(logs, DayOfWeek.Sunday, now), 0));

    Check("no entries means no weekday average",
        TrackerStats.AverageFor(new List<TrackerLog>(), DayOfWeek.Monday, now) is null);

    // ---- Calendar and gaps ----
    var daily = TrackerStats.DailyCounts(logs);
    Check("a calendar day carries its entry count",
        daily[new DateOnly(2026, 4, 15)] == 3
        && daily[new DateOnly(2026, 4, 8)] == 2
        && daily[new DateOnly(2026, 4, 1)] == 1);
    Check("a day with nothing logged is simply absent",
        !daily.ContainsKey(new DateOnly(2026, 4, 2)));

    var gaps = TrackerStats.WithGaps(logs).ToList();
    Check("gaps come back oldest first", gaps[0].Log.Timestamp == When(2026, 4, 1, 8, 0));
    Check("the first entry has no preceding gap", gaps[0].SincePrevious is null);
    Check("a gap measures back to the previous entry",
        gaps[1].SincePrevious == TimeSpan.FromDays(7),
        gaps[1].SincePrevious?.ToString());
    Check("every entry appears exactly once", gaps.Count == logs.Count);

    // A day's list is a slice of the history; its first entry still measures
    // back to the last one of an earlier day rather than showing no gap.
    {
        var aDay = TrackerStats.OnDay(logs, new DateOnly(2026, 4, 8)).ToList();
        var sliced = TrackerStats.WithGaps(aDay, logs).ToList();
        Check("a day's slice keeps only that day's entries",
            sliced.Count == aDay.Count && sliced.All(e => aDay.Contains(e.Log)));
        Check("the day's first entry measures back across midnight",
            sliced[0].SincePrevious == TimeSpan.FromDays(7),
            sliced[0].SincePrevious?.ToString());
        Check("the very first entry ever still has no gap",
            TrackerStats.WithGaps(
                TrackerStats.OnDay(logs, new DateOnly(2026, 4, 1)).ToList(), logs)
                .First().SincePrevious is null);
    }

    // ---- Bucketing uses the offset the entry was logged under ----
    {
        // The same instant, logged in two different zones. 2026-04-15 23:00
        // at +00:00 is 2026-04-16 09:00 at +10:00 — a different hour AND a
        // different day. Reading through the machine's zone would collapse
        // these two into whichever one this machine happens to agree with.
        var atHome = new TrackerLog
        {
            ItemId = "x",
            Timestamp = new DateTimeOffset(2026, 4, 15, 23, 0, 0, TimeSpan.Zero),
        };
        var abroad = new TrackerLog
        {
            ItemId = "x",
            Timestamp = new DateTimeOffset(2026, 4, 16, 9, 0, 0, TimeSpan.FromHours(10)),
        };

        Check("the two entries really are the same instant",
            atHome.Timestamp.ToUnixTimeMilliseconds() == abroad.Timestamp.ToUnixTimeMilliseconds());

        var both = new List<TrackerLog> { atHome, abroad };
        var buckets = TrackerStats.HourlyDistribution(both, StatWindow.AllTime, now);
        Check("each entry is bucketed by the local hour it was logged at",
            buckets[23] == 1 && buckets[9] == 1,
            $"23h={buckets[23]} 9h={buckets[9]}");

        var days = TrackerStats.DailyCounts(both);
        Check("and by the local day it was logged on",
            days[new DateOnly(2026, 4, 15)] == 1 && days[new DateOnly(2026, 4, 16)] == 1);

        Check("weekday follows the entry's own offset too",
            TrackerStats.HourlyDistributionFor(both, DayOfWeek.Wednesday).Sum() == 1
            && TrackerStats.HourlyDistributionFor(both, DayOfWeek.Thursday).Sum() == 1);
    }

    // ---- A rolling window is unaffected by a DST shift ----
    {
        // A rolling seven days is 168 hours of real elapsed time. Across a
        // spring-forward the local clocks move but the entries do not, so an
        // entry 167 hours back stays inside and one 169 hours back stays out.
        var after = new DateTimeOffset(2026, 3, 15, 12, 0, 0, TimeSpan.FromHours(-6));
        var inside = new TrackerLog { ItemId = "x", Timestamp = after.AddHours(-167) };
        var outside = new TrackerLog { ItemId = "x", Timestamp = after.AddHours(-169) };

        var across = new List<TrackerLog> { inside, outside };
        Check("a rolling window measures elapsed time across a DST shift",
            TrackerStats.Total(across, StatWindow.Rolling(7), after) == 1,
            TrackerStats.Total(across, StatWindow.Rolling(7), after).ToString());
    }

    // ---- Window round trips through the stored form ----
    foreach (var w in new[] { StatWindow.Today, StatWindow.AllTime, StatWindow.Rolling(21) })
        Check($"window '{w}' round trips through settings", StatWindow.Parse(w.ToString()) == w);

    Check("an unreadable stored window falls back to today",
        StatWindow.Parse("nonsense") == StatWindow.Today);
    Check("a missing stored window falls back to today", StatWindow.Parse(null) == StatWindow.Today);
}

// ---- Midnight projection ----
//
// "At this rate, you'd have n by midnight." A straight line through today's
// hours would count the night as hours still being logged. The projection takes
// the rest of the day from history instead, where the hours spent asleep are
// empty, and scales it by today's pace.
{
    TrackerLog At(DateTimeOffset at, double? amount = null, bool? known = null) =>
        new() { ItemId = "x", Timestamp = at, Amount = amount, TimeKnown = known };

    // Fourteen days, one entry an hour from 8am to 9pm and nothing overnight:
    // a usual day of 14, eight of them after 2pm.
    List<TrackerLog> Waking(double? amount = null)
    {
        var list = new List<TrackerLog>();
        for (var day = 1; day <= 14; day++)
            for (var hour = 8; hour <= 21; hour++)
                list.Add(At(When(2026, 4, day, hour, 0), amount));
        return list;
    }

    List<TrackerLog> WithToday(List<TrackerLog> history, int count, double? amount = null)
    {
        var list = history.ToList();
        for (var i = 0; i < count; i++)
            list.Add(At(When(2026, 4, 15, 8 + i % 6, 5 * (i / 6)), amount));
        return list;
    }

    var twoPm = When(2026, 4, 15, 14, 0);

    var onPace = TrackerStats.ProjectedByMidnight(WithToday(Waking(), 6), twoPm);
    Check("on a usual day's pace, the projection is a usual day",
        Near(onPace, 14), $"got {onPace}");
    Check("not the straight line through the hours so far, which counts the night",
        onPace is { } p1 && Math.Abs(p1 - 6.0 / 14 * 24) > 1);

    var busy = TrackerStats.ProjectedByMidnight(WithToday(Waking(), 12), twoPm);
    Check("twice the usual pace projects above a usual day",
        busy is > 14 and < 12 + 2 * 8, $"got {busy}");

    // At 8:30 one entry is twice the usual half. Without damping that would
    // double the rest of the day and project 28.
    var early = TrackerStats.ProjectedByMidnight(
        WithToday(Waking(), 0).Append(At(When(2026, 4, 15, 8, 5))).ToList(),
        When(2026, 4, 15, 8, 30));
    Check("one early entry does not double the projection",
        early is > 14 and < 21, $"got {early}");

    var late = TrackerStats.ProjectedByMidnight(WithToday(Waking(), 10), When(2026, 4, 15, 23, 0));
    Check("after the usual last entry, nothing more is projected",
        Near(late, 10), $"got {late}");

    Check("no projection for a tracker begun today",
        TrackerStats.ProjectedByMidnight(new[] { At(When(2026, 4, 15, 9, 0)) }, twoPm) is null);
    Check("no projection from history that never says when",
        TrackerStats.ProjectedByMidnight(
            new[] { At(When(2026, 4, 14, 9, 0), known: false), At(When(2026, 4, 15, 9, 0)) },
            twoPm) is null);

    var quarters = TrackerStats.ProjectedByMidnight(WithToday(Waking(0.25), 12, 0.25), twoPm);
    Check("amounts scale the projection, not change its shape",
        busy is { } b && Near(quarters, b * 0.25), $"got {quarters} against {busy}");

    // "As usual" leaves today's pace out: the usual rest of the day, added to
    // today as it stands. Same history, so the two methods can be told apart.
    var usual = ProjectionMethod.UsualDay;
    Check("as usual, a busy afternoon adds only the usual rest of the day",
        Near(TrackerStats.ProjectedByMidnight(WithToday(Waking(), 12), twoPm, usual), 12 + 8),
        $"got {TrackerStats.ProjectedByMidnight(WithToday(Waking(), 12), twoPm, usual)}");
    Check("where at this rate it adds more",
        busy is > 20, $"got {busy}");
    Check("as usual, on a usual day's pace, the two agree",
        Near(TrackerStats.ProjectedByMidnight(WithToday(Waking(), 6), twoPm, usual), 14));
    Check("as usual, a tracker begun today still has no projection",
        TrackerStats.ProjectedByMidnight(new[] { At(When(2026, 4, 15, 9, 0)) }, twoPm, usual) is null);

    // Stored per item, as a word, and as nothing at all for the default.
    var methods = new TrackerData
    {
        Items =
        {
            new TrackerItem { Id = "a", Name = "Default" },
            new TrackerItem { Id = "b", Name = "Usual", Projection = "  USUAL " },
            new TrackerItem { Id = "c", Name = "Junk", Projection = "sideways" },
            new TrackerItem { Id = "d", Name = "Explicit default", Projection = "rate" },
        },
    }.Normalize();
    Check("an item that never chose stores no projection field",
        methods.Items[0].Projection is null && methods.Items[0].ProjectionReading == ProjectionMethod.AtThisRate);
    Check("an oddly-cased choice is rewritten as the word it was read as",
        methods.Items[1].Projection == "usual" && methods.Items[1].ProjectionReading == ProjectionMethod.UsualDay,
        methods.Items[1].Projection);
    Check("and a word the app does not know reads as the default, and is dropped",
        methods.Items[2].Projection is null && methods.Items[3].Projection is null);
    var methodsJson = JsonSerializer.Serialize(methods, VaultFileIo.Json);
    Check("which leaves no projection key in the file for a default item",
        System.Text.RegularExpressions.Regex.Matches(methodsJson, "\"projection\"").Count == 1, methodsJson.Length.ToString());
    Check("and the choice survives a round trip",
        JsonSerializer.Deserialize<TrackerData>(methodsJson)!.Normalize().Items[1].ProjectionReading
            == ProjectionMethod.UsualDay);

    // A tracker started at 8am counts its first day as a whole day. Starting
    // the history at the entry would make two days of 14 into 1⅔ days and read
    // a usual day of 16.8. Two days, because a single partial one is floored to
    // a whole day anyway and would hide the difference.
    var twoDays = TrackerStats.ProjectedByMidnight(
        new[] { 13, 14 }.SelectMany(d => Enumerable.Range(8, 14)
            .Select(h => At(When(2026, 4, d, h, 0)))).ToList(),
        When(2026, 4, 15, 0, 30));
    Check("history begun at 8am counts its first day as a whole day",
        Near(twoDays, 14), $"got {twoDays}");
}

// ---- Elapsed-time wording ----
{
    Check("seconds alone under a minute",
        TrackerViewModel.Describe(TimeSpan.FromSeconds(9)) == "9s");
    Check("minutes and seconds under an hour",
        TrackerViewModel.Describe(TimeSpan.FromSeconds(125)) == "2m 5s");
    Check("hours, minutes and seconds under a day",
        TrackerViewModel.Describe(new TimeSpan(3, 4, 5)) == "3h 4m 5s");

    // Past a day, hours stop being readable and stop fitting the card.
    Check("days once it is past one",
        TrackerViewModel.Describe(TimeSpan.FromHours(30)) == "1d 6h",
        TrackerViewModel.Describe(TimeSpan.FromHours(30)));
    Check("a long gap stays short to read",
        TrackerViewModel.Describe(TimeSpan.FromHours(5588)) == "232d 20h",
        TrackerViewModel.Describe(TimeSpan.FromHours(5588)));
    Check("exactly one day crosses over",
        TrackerViewModel.Describe(TimeSpan.FromDays(1)) == "1d 0h");
    Check("a minute under a day does not",
        TrackerViewModel.Describe(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1)) == "23h 59m 0s",
        TrackerViewModel.Describe(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1)));

    Check("a negative span reads as zero rather than as minus",
        TrackerViewModel.Describe(TimeSpan.FromSeconds(-5)) == "0s");
}

// ---- Distribution bars ----
{
    var hourly = new double[24];
    hourly[9] = 100;
    hourly[10] = 50;
    hourly[11] = 1;

    var bars = TrackerStats.ToBars(hourly, 150);

    Check("there is a bar per hour", bars.Count == 24);
    Check("the busiest hour fills the graph", Math.Abs(bars[9].Height - 150) < 1e-9,
        bars[9].Height.ToString());
    Check("half as many is half as tall", Math.Abs(bars[10].Height - 75) < 1e-9,
        bars[10].Height.ToString());
    Check("an empty hour has no bar at all", bars[0].Height == 0 && !bars[0].HasCount);

    // A single entry beside an hour holding a hundred scales to 1.5px, which
    // does not draw. The floor is what keeps the quietest hours visible —
    // and those are exactly the ones being looked for.
    Check("a lone entry is still drawn", bars[11].Height >= 3, bars[11].Height.ToString());
    Check("but is still shorter than a busy hour", bars[11].Height < bars[10].Height);

    Check("an empty hour shows no number", bars[0].TotalText == "");
    Check("a counted hour shows its number", bars[9].TotalText == "100");

    // Fractional totals, which is what an hour on a measured tracker holds.
    {
        var fractional = new double[24];
        fractional[8] = 2.5;
        fractional[9] = 1.25;

        // Three tenths, summed the way an hour bucket sums them. In binary this
        // is 0.30000000000000004, and rendering that in a graph — or worse, in
        // the tooltip, which is where it escaped before — is the visible face of
        // a float bug. The format is what hides it.
        fractional[10] = 0.1 + 0.1 + 0.1;

        var frac = TrackerStats.ToBars(fractional, 150);

        Check("a fractional peak fills the graph",
            Math.Abs(frac[8].Height - 150) < 1e-9, frac[8].Height.ToString());
        Check("and half of it is half as tall",
            Math.Abs(frac[9].Height - 75) < 1e-9, frac[9].Height.ToString());
        Check("a fractional total is written without trailing zeros",
            frac[8].TotalText == "2.5", frac[8].TotalText);
        Check("and keeps its decimals when it has them",
            frac[9].TotalText == "1.25", frac[9].TotalText);
        Check("float noise never reaches the screen",
            frac[10].TotalText == "0.3", frac[10].TotalText);

        // The visibility floor still applies when the small value is a
        // fraction rather than a lone entry.
        var tiny = new double[24];
        tiny[1] = 100;
        tiny[2] = 0.1;
        var tinyBars = TrackerStats.ToBars(tiny, 150);
        Check("a tiny fractional total is still drawn",
            tinyBars[2].Height >= 3, tinyBars[2].Height.ToString());
        Check("and still reads as itself", tinyBars[2].TotalText == "0.1");
    }

    // Every column carrying a label gives the row a minimum width of 24 labels,
    // which is what pushed two side-by-side graphs past the right of the window.
    var sparse = TrackerStats.ToBars(hourly, 110, 3);
    Check("labelling every third hour leaves the rest blank",
        sparse.Count(b => b.Label != "") == 8,
        sparse.Count(b => b.Label != "").ToString());
    Check("and labels the hours it keeps",
        sparse[0].Label == "12am" && sparse[3].Label == "3am" && sparse[21].Label == "9pm");
    Check("a blank label does not hide the bar", sparse[10].Height > 0 && sparse[10].Label == "");

    // Thinning the labels does not make the graph narrower, and believing it
    // did was the mistake: the columns are uniform, so all twenty-four take the
    // width of the single widest label. The narrow graphs keep every label and
    // stagger them onto two lines instead, which is what this flag drives.
    Check("labels alternate between the two lines",
        bars.Where(b => b.Hour % 2 == 0).All(b => !b.IsLabelLow)
        && bars.Where(b => b.Hour % 2 == 1).All(b => b.IsLabelLow));
    Check("so no two neighbouring labels share a line",
        bars.Zip(bars.Skip(1)).All(p => p.First.IsLabelLow != p.Second.IsLabelLow));

    Check("each bar carries the band it was scaled against",
        sparse.All(b => Math.Abs(b.BandHeight - 110) < 1e-9)
        && bars.All(b => Math.Abs(b.BandHeight - 150) < 1e-9));
    Check("a full-height bar exactly fills its band",
        Math.Abs(bars[9].Height - bars[9].BandHeight) < 1e-9);

    Check("hours are labelled round the clock",
        bars[0].Label == "12am" && bars[9].Label == "9am"
        && bars[12].Label == "12pm" && bars[23].Label == "11pm",
        $"{bars[0].Label} {bars[12].Label} {bars[23].Label}");

    // An entirely empty graph must not divide by its own zero peak.
    var empty = TrackerStats.ToBars(new double[24], 150);
    Check("an empty graph draws no bars and does not divide by zero",
        empty.Count == 24 && empty.All(b => b.Height == 0));
}

// ---- Month grid ----
{
    var now = When(2026, 4, 15, 12, 0);
    var logs = new List<TrackerLog>
    {
        new() { ItemId = "x", Timestamp = When(2026, 4, 1, 9, 0) },
        new() { ItemId = "x", Timestamp = When(2026, 4, 15, 9, 0) },
        new() { ItemId = "x", Timestamp = When(2026, 4, 15, 10, 0) },
        new() { ItemId = "x", Timestamp = When(2026, 3, 31, 9, 0) },
    };

    // 2026-04-01 is a Wednesday, so a Sunday-start month needs three blanks.
    var april = TrackerStats.Month(logs, 2026, 4, now, DayOfWeek.Sunday);
    Check("the month is padded to the right weekday",
        april.Take(3).All(d => d.IsBlank) && !april[3].IsBlank, "3 blanks expected");
    Check("the first real cell is the 1st", april[3].Date == new DateOnly(2026, 4, 1));
    Check("April has 30 days plus its padding", april.Count == 33, april.Count.ToString());

    Check("a day carries its entry count",
        april.Single(d => d.Date == new DateOnly(2026, 4, 15)).Total == 2);
    Check("a day with one entry counts one",
        april.Single(d => d.Date == new DateOnly(2026, 4, 1)).Total == 1);
    Check("a quiet day counts zero and shows nothing",
        april.Single(d => d.Date == new DateOnly(2026, 4, 2)) is { Total: 0, TotalText: "" });

    // The entry on 31 March belongs to March, not to April's first cell.
    Check("a neighbouring month's entry does not leak in",
        april.Where(d => !d.IsBlank).Sum(d => d.Total) == 3);

    Check("today is marked", april.Single(d => d.Date == new DateOnly(2026, 4, 15)).IsToday);
    Check("and nothing else is",
        april.Count(d => d.IsToday) == 1);

    Check("a padding cell is not a day",
        april[0] is { IsBlank: true, DayText: "", TotalText: "" });

    // A Monday-start week shifts the padding by one, which is the whole reason
    // the start day is a parameter rather than assumed.
    var mondayFirst = TrackerStats.Month(logs, 2026, 4, now, DayOfWeek.Monday);
    Check("the week start moves the padding",
        mondayFirst.TakeWhile(d => d.IsBlank).Count() == 2,
        mondayFirst.TakeWhile(d => d.IsBlank).Count().ToString());

    // February 2028 is a leap February starting on a Tuesday.
    var leap = TrackerStats.Month(new List<TrackerLog>(), 2028, 2, now, DayOfWeek.Sunday);
    Check("a leap February has 29 days",
        leap.Count(d => !d.IsBlank) == 29, leap.Count(d => !d.IsBlank).ToString());
    Check("and no day is marked today in another year", leap.All(d => !d.IsToday));

    // Picking a day out for the detail dialog.
    var onThe15th = TrackerStats.OnDay(logs, new DateOnly(2026, 4, 15)).ToList();
    Check("a day's entries can be listed", onThe15th.Count == 2);
    Check("oldest first", onThe15th[0].Timestamp < onThe15th[1].Timestamp);
    Check("a day with nothing lists nothing",
        !TrackerStats.OnDay(logs, new DateOnly(2026, 4, 2)).Any());
}

// ---- CSV export ----
{
    var logs = new List<TrackerLog>
    {
        new() { ItemId = "x", Timestamp = When(2026, 4, 1, 8, 0), Remark = "plain" },
        new() { ItemId = "x", Timestamp = When(2026, 4, 1, 14, 30), Remark = "a, b" },
        new() { ItemId = "x", Timestamp = When(2026, 4, 2, 8, 0), Remark = "she said \"no\"" },
        new() { ItemId = "x", Timestamp = When(2026, 4, 2, 9, 0), Remark = "line\nbreak" },
    };

    var csv = TrackerCsv.Write("Coffee", null, logs);
    var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    Check("csv starts with a header", lines[0] == TrackerCsv.Header, lines[0]);

    // Dates are written ISO, not in whatever short format this machine prefers:
    // an exported file gets read somewhere else.
    Check("csv writes an unambiguous date",
        lines[1].Contains("2026-04-01,08:00:00", StringComparison.Ordinal), lines[1]);

    Check("the first entry has no gap", lines[1].EndsWith(",,plain", StringComparison.Ordinal), lines[1]);
    Check("a gap is written in hours",
        lines[2].Contains(",6.50,", StringComparison.Ordinal), lines[2]);

    // An item with no unit leaves the column empty but still writes an amount
    // of 1 on every row, so SUM(Amount) over the file equals the entry count
    // rather than nothing.
    Check("an item with no unit writes an empty unit column",
        lines[1].Contains("Coffee,,2026-04-01", StringComparison.Ordinal), lines[1]);
    Check("and still writes an amount of one",
        lines[1].Contains(",08:00:00,1,", StringComparison.Ordinal), lines[1]);

    // The HTML tracker replaced commas with semicolons, quietly rewriting the
    // user's own text. Quoting keeps the remark intact.
    Check("a remark containing a comma is quoted, not rewritten",
        lines[2].EndsWith("\"a, b\"", StringComparison.Ordinal), lines[2]);
    Check("and the comma survives", csv.Contains("a, b", StringComparison.Ordinal));

    Check("an embedded quote is doubled",
        lines[3].EndsWith("\"she said \"\"no\"\"\"", StringComparison.Ordinal), lines[3]);

    // A newline inside a quoted field is legal CSV and must not be mangled;
    // splitting on '\n' means it spans two of our "lines", which is correct.
    Check("a remark containing a newline is quoted",
        csv.Contains("\"line\nbreak\"", StringComparison.Ordinal));

    Check("a field needing no quoting is left bare",
        lines[1].Contains("Coffee,", StringComparison.Ordinal) && !lines[1].Contains("\"Coffee\""));

    var itemQuoted = TrackerCsv.Write("Tea, black", null, new List<TrackerLog>
    {
        new() { ItemId = "x", Timestamp = When(2026, 4, 1, 8, 0) },
    });
    Check("an item name containing a comma is quoted too",
        itemQuoted.Contains("\"Tea, black\"", StringComparison.Ordinal));

    Check("an empty tracker still exports its header",
        TrackerCsv.Write("Coffee", null, new List<TrackerLog>()).Trim() == TrackerCsv.Header);

    // An item measured in something writes its unit on every row and the
    // entries' real amounts, fractions included.
    var measured = TrackerCsv.Write("Water", "L", new List<TrackerLog>
    {
        new() { ItemId = "x", Timestamp = When(2026, 4, 1, 8, 0), Amount = 0.25 },
        new() { ItemId = "x", Timestamp = When(2026, 4, 1, 9, 0) },
    });
    var measuredLines = measured.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    Check("a unit is written on every row",
        measuredLines[1].StartsWith("Water,L,", StringComparison.Ordinal), measuredLines[1]);
    Check("a fractional amount survives export",
        measuredLines[1].Contains(",08:00:00,0.25,", StringComparison.Ordinal), measuredLines[1]);
    Check("and an entry that set none still reads as one",
        measuredLines[2].Contains(",09:00:00,1,", StringComparison.Ordinal), measuredLines[2]);
}

// ---- Quick log: the tray's one-click entry, with no UI in the way ----
{
    var quickRoot = Path.Combine(root, "quick");
    var quickStore = new TrackerStore(quickRoot) { LogTrust = new SettingsService(quickRoot + ".json") };

    Check("there is no tracker yet",
        !File.Exists(Path.Combine(quickRoot, TrackerStore.DefaultFileName)));

    // A first log with no tracker on disk has to create one rather than fail:
    // the tray is reachable before the tracker has ever been opened.
    var first = TrackerQuickLog.Append(quickStore, When(2026, 5, 1, 9, 0));
    Check("logging from the tray creates the tracker", first.Logged, first.Message);
    Check("and names the item it logged against", first.ItemName == TrackerData.DefaultItemName,
        first.ItemName);

    var afterFirst = quickStore.OpenUnprotected(quickStore.ReadFile(quickStore.DefaultPath));
    Check("the entry is on disk", afterFirst.Logs.Count == 1);
    Check("at the time it was logged",
        afterFirst.Logs[0].Timestamp == When(2026, 5, 1, 9, 0));

    TrackerQuickLog.Append(quickStore, When(2026, 5, 1, 10, 0));
    var afterSecond = quickStore.OpenUnprotected(quickStore.ReadFile(quickStore.DefaultPath));
    Check("a second entry appends rather than replacing", afterSecond.Logs.Count == 2);

    // The tray records exactly one, even on an item measured in something, and
    // says so in the label. Anything else would write a quantity the user never
    // chose, from a click that gives them no chance to correct it.
    {
        var measuredFile = quickStore.ReadFile(quickStore.DefaultPath);
        var measuredData = quickStore.OpenUnprotected(measuredFile);
        measuredData.ActiveItem.Unit = "L";
        measuredData.ActiveItem.Name = "Water";
        quickStore.ApplyData(measuredFile, measuredData, null);
        quickStore.Save(quickStore.DefaultPath, measuredFile);

        var measuredLog = TrackerQuickLog.Append(quickStore, When(2026, 5, 1, 11, 0));
        Check("the tray names the amount it logged",
            measuredLog.Message == "Logged 1 L Water.", measuredLog.Message);

        var afterMeasured = quickStore.OpenUnprotected(quickStore.ReadFile(quickStore.DefaultPath));
        var newest = afterMeasured.Logs.Last();
        Check("and writes no amount at all", newest.Amount is null);
        Check("which reads as one", newest.Value == 1);

        var status = TrackerQuickLog.Read(quickStore, When(2026, 5, 1, 11, 30));
        Check("the tray status carries the unit", status.Unit == "L", status.Unit);

        Check("an item with no unit is described plainly",
            TrackerQuickLog.Describe("Coffee", null) == "Coffee");
        Check("and one with a unit names the amount",
            TrackerQuickLog.Describe("Water", "L") == "1 L Water");

        // Put it back, so the checks after this see the item they expect.
        var restoreFile = quickStore.ReadFile(quickStore.DefaultPath);
        var restore = quickStore.OpenUnprotected(restoreFile);
        restore.ActiveItem.Unit = null;
        restore.ActiveItem.Name = TrackerData.DefaultItemName;
        restore.Logs.RemoveAll(l => l.Timestamp == When(2026, 5, 1, 11, 0));
        quickStore.ApplyData(restoreFile, restore, null);
        quickStore.Save(quickStore.DefaultPath, restoreFile);
    }

    // It must follow the item the user selected, not always the first one.
    var renamed = quickStore.OpenUnprotected(quickStore.ReadFile(quickStore.DefaultPath));
    var second = new TrackerItem { Name = "Tea", Goals = [new CardGoal { Measure = "sinceLast", Target = 60 }] };
    renamed.Items[0].Goals = [new CardGoal { Measure = "sinceLast", Target = 60 }];
    renamed.Items.Add(second);
    renamed.ActiveItemId = second.Id;
    var envelope = quickStore.ReadFile(quickStore.DefaultPath);
    quickStore.ApplyData(envelope, renamed, null);
    quickStore.Save(quickStore.DefaultPath, envelope);

    Check("the tray menu names the active item",
        TrackerQuickLog.ActiveItemName(quickStore) == "Tea");

    Check("a new tracker has no goal to report",
        TrackerQuickLog.Read(new TrackerStore(Path.Combine(root, "quick-fresh")),
            When(2026, 5, 1, 10, 0)).GoalRemaining is null);

    var third = TrackerQuickLog.Append(quickStore, When(2026, 5, 1, 11, 0));
    Check("and logs against it", third.ItemName == "Tea", third.ItemName);

    var afterThird = quickStore.OpenUnprotected(quickStore.ReadFile(quickStore.DefaultPath));
    Check("the entry is filed under the active item",
        afterThird.LogsFor(second.Id).Count() == 1);
    Check("leaving the other item's history alone",
        afterThird.Logs.Count == 3);

    // The tray shows how long is left beside the item name, so the two things
    // worth knowing are readable without opening the window. Tea's only entry
    // is the one just logged at 11:00, against its 60-minute goal.
    {
        var justLogged = TrackerQuickLog.Read(quickStore, When(2026, 5, 1, 11, 0));
        Check("the tray reports the active item and its countdown together",
            justLogged.ItemName == "Tea" && justLogged.GoalRemaining == TimeSpan.FromMinutes(60),
            $"{justLogged.ItemName} / {justLogged.GoalRemaining}");

        Check("and counts down as time passes",
            TrackerQuickLog.Read(quickStore, When(2026, 5, 1, 11, 15)).GoalRemaining
                == TimeSpan.FromMinutes(45),
            TrackerQuickLog.Read(quickStore, When(2026, 5, 1, 11, 15)).GoalRemaining?.ToString());

        Check("and floors at zero once the goal has passed",
            TrackerQuickLog.Read(quickStore, When(2026, 5, 1, 23, 0)).GoalRemaining
                == TimeSpan.Zero);

        // The countdown is the active item's, not whichever item was logged
        // longest ago — switching items has to move it.
        var firstItemId = afterThird.Items[0].Id;
        afterThird.ActiveItemId = firstItemId;
        var env = quickStore.ReadFile(quickStore.DefaultPath);
        quickStore.ApplyData(env, afterThird, null);
        quickStore.Save(quickStore.DefaultPath, env);

        var switched = TrackerQuickLog.Read(quickStore, When(2026, 5, 1, 11, 0));
        Check("switching the active item moves the countdown with it",
            switched.ItemName != "Tea" && switched.GoalRemaining == TimeSpan.Zero,
            $"{switched.ItemName} / {switched.GoalRemaining}");
    }

    // A protected tracker cannot be logged into without a password, and a tray
    // action that opens a modal prompt is not a one-click action. It has to say
    // so rather than silently do nothing.
    var lockedRoot = Path.Combine(root, "quick-locked");
    var lockedStore = new TrackerStore(lockedRoot);
    var lockedData = TrackerData.CreateDefault();
    var lockedFile = new VaultFile();
    lockedStore.ApplyData(lockedFile, lockedData, SecretKey.Create("pass", fast));
    lockedStore.Save(lockedStore.DefaultPath, lockedFile);

    var refused = TrackerQuickLog.Append(lockedStore, When(2026, 5, 1, 9, 0));
    Check("a protected tracker refuses a quick log", !refused.Logged);
    Check("and explains why", refused.Message.Contains("password protected", StringComparison.Ordinal),
        refused.Message);
    Check("without naming an item it cannot see", refused.ItemName is null);
    Check("the tray menu falls back to a generic label",
        TrackerQuickLog.ActiveItemName(lockedStore) is null);

    // An unwritable location is reported, not thrown: an unhandled exception
    // from a tray menu takes the process down with no explanation and the icon
    // simply vanishes.
    //
    // Made genuinely unwritable by putting a *file* where the directory would
    // have to go. Merely deleting the directory does not do it — Save creates
    // one on the way past, which is correct, and would have made this a test
    // of nothing.
    var blocker = Path.Combine(root, "quick-blocked");
    File.WriteAllText(blocker, "not a directory");

    var brokenStore = new TrackerStore(Path.Combine(blocker, "inside"), createIfMissing: false);
    var broken = TrackerQuickLog.Append(brokenStore, When(2026, 5, 1, 9, 0));

    Check("a quick log that cannot write reports rather than throws", !broken.Logged);
    Check("and says what went wrong",
        broken.Message.StartsWith("Could not log:", StringComparison.Ordinal), broken.Message);
    Check("and the tray label falls back rather than throwing",
        TrackerQuickLog.ActiveItemName(brokenStore) is null);
}

// ---- Backups: versions ----
{
    var backupStore = Path.Combine(root, "backup", "Folders");
    var vaults = new VaultStore(backupStore);
    var versions = BackupService.VersionsDirectoryFor(backupStore);

    // Beside the store, never inside it: the vault directory's hardening treats
    // any subdirectory as the user's own and stops tightening the permissions.
    Check("versions live beside the store, not inside it",
        !AppPaths.IsUnder(versions, backupStore), versions);

    var path = vaults.CreateFolder("Notes");
    var at = new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);

    // Nothing is preserved before the first save — there is no previous
    // content, and a version of an empty file is noise.
    var fresh = Path.Combine(backupStore, "never-written" + VaultStore.Extension);
    Check("a file that does not exist yet has nothing to preserve",
        BackupService.Snapshot(fresh, versions, 5, TimeSpan.Zero, at) is null);

    Check("saving over a file preserves what was there",
        BackupService.Snapshot(path, versions, 5, TimeSpan.Zero, at) is not null);
    Check("and the version is readable as a vault",
        VaultFileIo.Read(BackupService.VersionsOf(path, versions)[0]).Title == "Notes");

    // Saving is event-driven and constant, so the history has to be spaced out
    // or it becomes a hundred copies of one afternoon and nothing older.
    Check("a second save moments later does not take another version",
        BackupService.Snapshot(path, versions, 5, TimeSpan.FromMinutes(5),
            at.AddSeconds(30)) is null);
    Check("but one well after the last does",
        BackupService.Snapshot(path, versions, 5, TimeSpan.FromMinutes(5),
            at.AddMinutes(10)) is not null);

    for (var i = 0; i < 8; i++)
        BackupService.Snapshot(path, versions, 5, TimeSpan.Zero, at.AddHours(i + 1));

    var kept = BackupService.VersionsOf(path, versions);
    Check("only the newest versions are kept", kept.Count == 5, kept.Count.ToString());
    Check("and they come back newest first",
        kept.SequenceEqual(kept.OrderByDescending(p => p, StringComparer.Ordinal)));

    Check("one folder's versions do not include another's",
        BackupService.VersionsOf(Path.Combine(backupStore, "Other" + VaultStore.Extension), versions)
            .Count == 0);

    if (!OperatingSystem.IsWindows())
        Check("a version is readable only by its owner",
            (File.GetUnixFileMode(kept[0]) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0);

    // ---- Restoring ----
    vaults.RenameFolder(path, "Renamed since");
    Check("the live file has moved on", VaultFileIo.Read(path).Title == "Renamed since");

    var restoreFrom = BackupService.VersionsOf(path, versions).Last();
    BackupService.Restore(restoreFrom, path, versions, 5, at.AddDays(1));

    Check("restoring puts the old contents back",
        VaultFileIo.Read(path).Title == "Notes", VaultFileIo.Read(path).Title);

    // Restoring the wrong version has to be undoable too.
    Check("and takes a version of what it replaced first",
        BackupService.VersionsOf(path, versions)
            .Any(v => VaultFileIo.Read(v).Title == "Renamed since"));
}

// ---- Backups: the policy that drives them ----
{
    var policyStore = Path.Combine(root, "policy", "Folders");

    Check("retention of zero keeps nothing",
        BackupPolicy.For(policyStore, 0).VersionsDirectory is null);
    Check("and a real retention points beside the store",
        BackupPolicy.For(policyStore, 5).VersionsDirectory
            == BackupService.VersionsDirectoryFor(policyStore));
    Check("versions are spaced out rather than taken on every save",
        BackupPolicy.For(policyStore, 5).Throttle > TimeSpan.Zero);

    // Saving is the single choke point for every stored file, so a version is
    // taken there — but only once the application has asked for it. A harness
    // writing to a temp directory must not start leaving copies around.
    Check("nothing is kept until the application says so",
        VaultFileIo.Backups.VersionsDirectory is null);

    var hooked = new VaultStore(policyStore);
    var hookedPath = hooked.CreateFolder("Hooked");
    var hookedVersions = BackupService.VersionsDirectoryFor(policyStore);

    Check("so an unconfigured save keeps no version",
        !Directory.Exists(hookedVersions) || BackupService.VersionsOf(hookedPath, hookedVersions).Count == 0);

    var saved = new List<string>();
    void Watch(string p, VaultFile _) => saved.Add(p);

    VaultFileIo.Backups = BackupPolicy.For(policyStore, 3) with { Throttle = TimeSpan.Zero };
    VaultFileIo.Saved += Watch;
    try
    {
        hooked.RenameFolder(hookedPath, "Hooked again");

        Check("a configured save keeps the version it replaced",
            BackupService.VersionsOf(hookedPath, hookedVersions).Count == 1);
        Check("and the version holds what was there before",
            VaultFileIo.Read(BackupService.VersionsOf(hookedPath, hookedVersions)[0]).Title == "Hooked");

        Check("every save is announced, so a second copy can follow it",
            saved.Contains(hookedPath), string.Join(", ", saved));
    }
    finally
    {
        VaultFileIo.Saved -= Watch;
        VaultFileIo.Backups = BackupPolicy.None;
    }

    Check("and it can be turned off again", VaultFileIo.Backups.VersionsDirectory is null);
}

// ---- Backups: mirror ----
{
    var backupStore = Path.Combine(root, "mirror-src", "Folders");
    var vaults = new VaultStore(backupStore);
    vaults.CreateFolder("One");
    vaults.CreateFolder("Two");
    new TrackerStore(backupStore) { LogTrust = new SettingsService(backupStore + ".json") }.OpenOrCreateDefault();

    // Something of the user's own, which is not ours to copy anywhere.
    File.WriteAllText(Path.Combine(backupStore, "their-notes.txt"), "not ours");

    var mirror = Path.Combine(root, "mirror-dst");
    BackupService.EnrollMirror(backupStore, mirror);
    Check("mirroring copies the store", BackupService.Mirror(backupStore, mirror) == 3);

    Check("the folders arrived",
        Directory.EnumerateFiles(mirror, "*" + VaultStore.Extension).Count() == 2);
    Check("and the tracker did too",
        File.Exists(Path.Combine(mirror, TrackerStore.DefaultFileName)));
    Check("but the user's own file was left where it was",
        !File.Exists(Path.Combine(mirror, "their-notes.txt")));

    // A mirror onto a slow or remote disk should not rewrite everything each
    // time; only what actually changed.
    Check("an unchanged store copies nothing the second time",
        BackupService.Mirror(backupStore, mirror) == 0);

    vaults.RenameFolder(Path.Combine(backupStore, "One" + VaultStore.Extension), "One renamed");
    Check("a changed file is copied again", BackupService.Mirror(backupStore, mirror) == 1);

    // A folder deleted here must not live on in the copy — a mirror that only
    // grew would keep resurrecting things the user had deleted.
    vaults.DeleteFolder(Path.Combine(backupStore, "Two" + VaultStore.Extension));
    BackupService.Mirror(backupStore, mirror);
    Check("a deleted folder is removed from the copy",
        !File.Exists(Path.Combine(mirror, "Two" + VaultStore.Extension)));

    var refused = 0;
    foreach (var bad in new[] { backupStore, Path.Combine(backupStore, "inside") })
    {
        try { BackupService.Mirror(backupStore, bad); }
        catch (IOException) { refused++; }
    }
    Check("a copy onto or inside the original is refused", refused == 2, refused.ToString());
}

// ---- Backups: archive ----
{
    var backupStore = Path.Combine(root, "archive-src", "Folders");
    var vaults = new VaultStore(backupStore);
    vaults.CreateFolder("Archived");
    File.WriteAllText(Path.Combine(backupStore, "theirs.txt"), "not ours");

    var zip = Path.Combine(root, BackupService.ArchiveName(
        new DateTimeOffset(2026, 5, 1, 14, 32, 0, TimeSpan.Zero)));

    Check("the archive is named for when it was taken",
        Path.GetFileName(zip) == "Daybook-20260501-1432.zip", Path.GetFileName(zip));

    BackupService.WriteArchive(vaults, zip);
    Check("the archive was written", File.Exists(zip));

    using (var opened = System.IO.Compression.ZipFile.OpenRead(zip))
    {
        Check("it holds the folder", opened.Entries.Any(e => e.Name.EndsWith(VaultStore.Extension)));
        Check("and nothing of the user's own", opened.Entries.All(e => e.Name != "theirs.txt"));
    }

    // Taking one twice over must not fail on the existing file.
    BackupService.WriteArchive(vaults, zip);
    Check("archiving again replaces the previous one", File.Exists(zip));
}

// ---- Alarms: the alarmStore ----
{
    var alarmDir = Path.Combine(root, "alarms");
    Directory.CreateDirectory(alarmDir);
    var alarmFile = Path.Combine(alarmDir, "alarms.json");

    var alarmStore = new AlarmStore(alarmDir);
    Check("no alarms file means no alarms", alarmStore.Current.Alarms.Count == 0 && alarmStore.LoadError is null);
    Check("and nothing is written until there is something to write", !File.Exists(alarmFile));

    // A pending alarm and a spent one, with delivery flags that differ from the
    // defaults in every position — a round trip that only exercises `true` would
    // pass against a alarmStore that never wrote the field at all.
    var due = When(2026, 9, 6, 7, 0);
    alarmStore.Current.Alarms.Add(new Alarm
    {
        Label = "Take pills",
        Schedule = new AlarmSchedule { At = due },
        Delivery = new AlarmDelivery
        {
            PlaySound = true,
            Notify = false,
            Banner = false,
            // A space and an apostrophe: what a real path looks like, and what
            // breaks anything that builds a shell command by pasting strings.
            SoundFile = "/home/someone/Music/Kylyn's alarms/wake up.ogg",
        },
    });
    alarmStore.Current.Alarms.Add(new Alarm
    {
        Label = "Stand up",
        IsEnabled = false,
        Schedule = new AlarmSchedule { At = When(2026, 9, 5, 14, 30) },
        Delivery = new AlarmDelivery { PlaySound = false, Notify = true, Banner = true },
        Outcome = AlarmOutcome.Missed,
        FiredAt = When(2026, 9, 5, 14, 30),
    });
    alarmStore.Current.LastSeen = When(2026, 9, 6, 6, 59);

    Check("saving reports success", alarmStore.Save());
    Check("the alarms file was written", File.Exists(alarmFile));
    Check("the alarms file has no BOM", File.ReadAllBytes(alarmFile)[0] != 0xEF);

    var back = new AlarmStore(alarmDir);
    Check("both alarms round trip", back.Current.Alarms.Count == 2);
    Check("the heartbeat round trips", back.Current.LastSeen == When(2026, 9, 6, 6, 59));

    var pills = back.Current.Alarms[0];
    Check("the label round trips", pills.Label == "Take pills", pills.Label);
    Check("the time round trips", pills.Schedule.At == due, $"{pills.Schedule.At}");
    Check("the delivery flags round trip individually",
        pills.Delivery.PlaySound && !pills.Delivery.Notify && !pills.Delivery.Banner);
    Check("a sound path with a space and an apostrophe survives",
        pills.Delivery.SoundFile == "/home/someone/Music/Kylyn's alarms/wake up.ogg",
        pills.Delivery.SoundFile);
    Check("a pending alarm has no outcome", pills.Outcome is null && !pills.IsSpent);

    var stood = back.Current.Alarms[1];
    Check("disabled round trips", !stood.IsEnabled);
    Check("the outcome round trips", stood.Outcome == AlarmOutcome.Missed, stood.Outcome);
    Check("a missed alarm reports the time it was due, not when it was found",
        stood.FiredAt == When(2026, 9, 5, 14, 30), $"{stood.FiredAt}");

    // Re-arming is what an edited time does. Leaving the outcome on would mean
    // the new time silently never arrives.
    stood.Rearm();
    Check("re-arming clears the outcome", !stood.IsSpent && stood.FiredAt is null && !stood.Acknowledged);
}

// ---- Alarms: a file that cannot be read is kept, not overwritten ----
{
    var badDir = Path.Combine(root, "alarms-bad");
    Directory.CreateDirectory(badDir);
    var badFile = Path.Combine(badDir, "alarms.json");

    File.WriteAllText(badFile, "{ this is not json at all");

    var alarmStore = new AlarmStore(badDir);
    Check("an unreadable alarms file is reported", alarmStore.LoadError is not null, alarmStore.LoadError);
    Check("it is set aside rather than deleted", File.Exists(badFile + ".bad"));
    Check("the broken contents are still there",
        File.ReadAllText(badFile + ".bad").Contains("not json at all"));
    Check("and the app carries on with no alarms", alarmStore.Current.Alarms.Count == 0);

    // Saving now must work: the broken file is out of the way, so there is
    // nothing left to destroy.
    alarmStore.Current.Alarms.Add(new Alarm { Label = "Fresh start" });
    Check("a new file can be written once the old one is safe", alarmStore.Save());
    Check("and it reads back", new AlarmStore(badDir).Current.Alarms.Count == 1);

    // A second casualty must not overwrite the first one's remains.
    File.WriteAllText(badFile, "{ broken again");
    var again = new AlarmStore(badDir);
    Check("a second bad file gets its own name", File.Exists(badFile + ".2.bad"),
        string.Join(",", Directory.EnumerateFiles(badDir).Select(Path.GetFileName)));
    Check("and the first one is untouched",
        File.ReadAllText(badFile + ".bad").Contains("not json at all"));
    Check("the second is reported too", again.LoadError is not null);
}

// ---- Alarms: hand-edited files are repaired, not rejected ----
{
    var oddDir = Path.Combine(root, "alarms-odd");
    Directory.CreateDirectory(oddDir);
    var oddFile = Path.Combine(oddDir, "alarms.json");

    // Valid JSON, but every field the user could plausibly get wrong by hand.
    File.WriteAllText(oddFile, """
    {
      "alarms": [
        {},
        { "id": "  ", "label": "   ", "schedule": { "kind": "" },
          "delivery": { "soundFile": "  " } },
        { "label": "Half spent", "outcome": "nonsense" },
        { "label": "Spent with no time", "outcome": "missed",
          "schedule": { "kind": "once", "at": "2026-09-05T14:30:00+00:00" } }
      ]
    }
    """);

    var alarmStore = new AlarmStore(oddDir);
    Check("valid-but-odd JSON is not treated as corrupt", alarmStore.LoadError is null, alarmStore.LoadError);
    Check("every alarm survived", alarmStore.Current.Alarms.Count == 4);
    Check("an empty object still gets an id and a label",
        alarmStore.Current.Alarms.All(a => !string.IsNullOrWhiteSpace(a.Id))
        && alarmStore.Current.Alarms[0].Label == Alarm.DefaultLabel);
    Check("ids are unique, so the list can tell them apart",
        alarmStore.Current.Alarms.Select(a => a.Id).Distinct().Count() == 4);
    Check("a blank kind falls back to once",
        alarmStore.Current.Alarms[1].Schedule.Kind == AlarmSchedule.OnceKind);
    Check("a blank sound path means the default, not a path to nowhere",
        alarmStore.Current.Alarms[1].Delivery.SoundFile is null);
    Check("an outcome nobody recognises is cleared rather than left stuck",
        alarmStore.Current.Alarms[2].Outcome is null);
    Check("a spent alarm with no fired time falls back to when it was due",
        alarmStore.Current.Alarms[3].FiredAt == When(2026, 9, 5, 14, 30),
        $"{alarmStore.Current.Alarms[3].FiredAt}");
}

// ---- Alarms: a schedule this build does not understand survives a save ----
{
    var fwdDir = Path.Combine(root, "alarms-forward");
    Directory.CreateDirectory(fwdDir);
    var fwdFile = Path.Combine(fwdDir, "alarms.json");

    // What a later version writing a yearly repeat would leave behind, plus a
    // whole field this build has never heard of.
    //
    // This fixture has had to move twice. It said "weekly" until weekly was
    // implemented, then "monthly" until monthly was — and each time, the
    // assertions below started passing for the wrong reason the day the kind
    // became real. It has to keep naming one genuinely beyond this build. The
    // field that must survive is "month", which nothing here reads: "dayOfMonth"
    // used to be that field, and is an ordinary property now.
    File.WriteAllText(fwdFile, """
    {
      "alarms": [
        {
          "id": "yearly1",
          "label": "Gym",
          "schedule": { "kind": "yearly", "time": "08:00:00", "month": 3, "dayOfMonth": 14 },
          "delivery": { "sound": true, "notify": true, "banner": true },
          "snooze": { "minutes": 9 }
        }
      ]
    }
    """);

    var alarmStore = new AlarmStore(fwdDir);
    Check("a yearly alarm loads without complaint", alarmStore.Current.Alarms.Count == 1
        && alarmStore.LoadError is null);

    var yearly = alarmStore.Current.Alarms[0];
    Check("this build knows it cannot handle it", !yearly.Schedule.IsSupported
        && !yearly.Schedule.IsKnownKind);
    Check("its kind is left alone rather than reset to once",
        yearly.Schedule.Kind == "yearly", yearly.Schedule.Kind);

    // The point of the whole exercise: editing something unrelated and saving
    // must not strip the parts this build could not parse. Losing "month" here
    // would leave a repeating alarm that no version can make sense of, sitting
    // in the list looking fine and never going off again.
    yearly.Label = "Gym (renamed here)";
    Check("it saves", alarmStore.Save());

    var raw = File.ReadAllText(fwdFile);
    Check("the month it repeats in survived a save by a build that cannot read it",
        raw.Contains("\"month\": 3"), raw);
    Check("and so did a field this build has never heard of", raw.Contains("\"snooze\""));
    Check("while the edit that was made did land", raw.Contains("Gym (renamed here)"));
}

// ---- Alarms: how the sound behaves survives a save, both ways ----
{
    var repDir = Path.Combine(root, "alarms-repeat");
    Directory.CreateDirectory(repDir);
    var repFile = Path.Combine(repDir, "alarms.json");

    // The delivery block is where the repeat settings live, and until they
    // arrived this class carried no extension data at all. A field inside it
    // that this build does not know is the case that used to be lost.
    File.WriteAllText(repFile, """
    {
      "alarms": [
        {
          "id": "loud1",
          "label": "Wake up",
          "schedule": { "kind": "once", "at": "2026-09-07T07:00:00+10:00" },
          "delivery": {
            "sound": true, "notify": true, "banner": true,
            "repeat": "until-dismissed",
            "fadeIn": 3
          }
        }
      ]
    }
    """);

    var repStore = new AlarmStore(repDir);
    var loud = repStore.Current.Alarms[0];

    Check("a repeat mode is read back off the disk",
        loud.Delivery.Repeat == AlarmRepeat.UntilDismissed, loud.Delivery.Repeat);
    Check("and the sound it describes goes on until stopped",
        SoundRepeat.NeedsStopping(loud.Delivery));

    // Editing the repeat is the ordinary thing to do to this alarm, and it must
    // not cost the fields a later version put beside it.
    loud.Delivery.Repeat = AlarmRepeat.Times;
    loud.Delivery.RepeatTimes = 4;
    Check("it saves", repStore.Save());

    var repRaw = File.ReadAllText(repFile);
    Check("a delivery field this build has never heard of survived the save",
        repRaw.Contains("\"fadeIn\""), repRaw);

    var repBack = new AlarmStore(repDir).Current.Alarms[0];
    Check("and the change that was made round trips",
        repBack.Delivery.Repeat == AlarmRepeat.Times && repBack.Delivery.RepeatTimes == 4,
        $"{repBack.Delivery.Repeat} {repBack.Delivery.RepeatTimes}");

    // An alarm written before any of this existed says nothing about repeating,
    // and has to keep behaving exactly as it did.
    File.WriteAllText(repFile, """
    {
      "alarms": [
        {
          "id": "old1", "label": "Bins",
          "schedule": { "kind": "once", "at": "2026-09-07T07:00:00+10:00" },
          "delivery": { "sound": true, "notify": true, "banner": true }
        }
      ]
    }
    """);

    var old = new AlarmStore(repDir).Current.Alarms[0];
    Check("an alarm from before repeating existed still plays once",
        old.Delivery.Repeat == AlarmRepeat.Once
        && !SoundRepeat.ShouldPlayAgain(old.Delivery, 1, TimeSpan.Zero));
}

// ---- Alarms: the file is ours, so it must not unharden the directory ----
if (!OperatingSystem.IsWindows())
{
    var withAlarms = Path.Combine(root, "alarms-beside-vaults");
    new VaultStore(withAlarms).CreateFolder("Notes");
    var alarms = new AlarmStore(withAlarms);
    alarms.Current.Alarms.Add(new Alarm { Label = "Wake" });
    alarms.Save();

    Check("the alarms file is owner-only, plain text or not",
        (File.GetUnixFileMode(Path.Combine(withAlarms, "alarms.json"))
         & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0);

    // Back to a directory from before the hardening existed.
    File.SetUnixFileMode(withAlarms,
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

    VaultFileIo.TryRestrictDirectory(withAlarms);

    // Exactly the trap the tracker fell into: a file the hardening does not
    // recognise reads as "this directory is the user's", and every vault beside
    // it stays world-readable. Silently.
    var mode = File.GetUnixFileMode(withAlarms);
    Check("an alarms file beside the vaults does not disable directory hardening",
        (mode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0, mode.ToString());

    // The wreckage of a failed load has to count as ours too, or a corrupt
    // alarms file would be enough to unharden the directory it sits in.
    File.WriteAllText(Path.Combine(withAlarms, "alarms.json.bad"), "{ broken");
    File.SetUnixFileMode(withAlarms,
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    VaultFileIo.TryRestrictDirectory(withAlarms);

    Check("nor does a set-aside broken one",
        (File.GetUnixFileMode(withAlarms) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
        File.GetUnixFileMode(withAlarms).ToString());
}

// ---- Alarms: relocation and backups carry the file along ----
{
    var aFrom = Path.Combine(root, "alarms-move-from");
    var aTo = Path.Combine(root, "alarms-move-to");
    Directory.CreateDirectory(aFrom);
    Directory.CreateDirectory(aTo);

    new VaultStore(aFrom).CreateFolder("Notes");
    var moving = new AlarmStore(aFrom);
    moving.Current.Alarms.Add(new Alarm { Label = "Comes along" });
    moving.Save();

    var movePlan = StorageRelocator.Plan(aFrom, aTo);
    Check("the alarms file is planned for", movePlan.Files.Contains("alarms.json"),
        string.Join(",", movePlan.Files));
    Check("the move succeeds", StorageRelocator.Move(movePlan, aFrom, aTo) is null);
    Check("the alarms arrived", new AlarmStore(aTo).Current.Alarms.Count == 1);
    Check("and did not stay behind", !File.Exists(Path.Combine(aFrom, "alarms.json")));

    var mirror = Path.Combine(root, "alarms-mirror");
    BackupService.EnrollMirror(aTo, mirror);
    BackupService.Mirror(aTo, mirror);
    Check("the mirror copies the alarms too", File.Exists(Path.Combine(mirror, "alarms.json")));

    var zip = Path.Combine(root, "alarms-archive.zip");
    BackupService.WriteArchive(new VaultStore(aTo, false), zip);
    using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
    Check("and so does the archive",
        archive.Entries.Any(e => e.Name == "alarms.json"),
        string.Join(",", archive.Entries.Select(e => e.Name)));
}

// ---- Alarms: what is due, what is late, what was missed ----
{
    var wake = TimeSpan.FromMinutes(10);
    var at = When(2026, 9, 6, 7, 0);

    // A fresh alarm set for `at`, every time — these tests mutate it.
    static Alarm Pending(DateTimeOffset when) =>
        new() { Label = "Wake", Schedule = new AlarmSchedule { At = when } };

    // The application running normally: heartbeat a tick ago.
    AlarmDueness Running(DateTimeOffset now, TimeSpan? grace = null) =>
        AlarmScheduler.Classify(Pending(at), now - TimeSpan.FromSeconds(30), now, grace ?? wake);

    // Nothing running for hours: what a closed app or a suspended machine looks
    // like from the outside. Both are the same three timestamps.
    AlarmDueness Absent(DateTimeOffset now, TimeSpan? grace = null) =>
        AlarmScheduler.Classify(Pending(at), at - TimeSpan.FromHours(6), now, grace ?? wake);

    Check("a second early is not due", Running(at - TimeSpan.FromSeconds(1)) == AlarmDueness.NotDue);
    Check("exactly on the second is due", Running(at) == AlarmDueness.Due);
    Check("a second late, while running, is due", Running(at + TimeSpan.FromSeconds(1)) == AlarmDueness.Due);

    // The heartbeat boundary: how stale it may be and still count as awake.
    Check("a heartbeat just inside the grace still counts as running",
        AlarmScheduler.Classify(Pending(at), at - AlarmScheduler.Grace + TimeSpan.FromSeconds(1),
            at + TimeSpan.FromSeconds(1), wake) == AlarmDueness.Due);
    Check("a heartbeat past the grace does not",
        AlarmScheduler.Classify(Pending(at), at - AlarmScheduler.Grace - TimeSpan.FromSeconds(1),
            at + TimeSpan.FromSeconds(1), wake) != AlarmDueness.Due);

    // An alarm due before the heartbeat was written should already have been
    // handled. Finding it now means a tick was missed, so it is a catch-up.
    Check("an alarm older than the heartbeat is not treated as a live ring",
        AlarmScheduler.Classify(Pending(at), at + TimeSpan.FromMinutes(1),
            at + TimeSpan.FromMinutes(2), wake) != AlarmDueness.Due);

    // The wake grace, on both sides. Fed from the value under test, not a
    // literal 10, so changing the default cannot quietly invalidate this.
    Check("just inside the wake grace rings late", Absent(at + wake - TimeSpan.FromSeconds(1)) == AlarmDueness.Late);
    Check("exactly on the wake grace still rings late", Absent(at + wake) == AlarmDueness.Late);
    Check("a second past it is missed", Absent(at + wake + TimeSpan.FromSeconds(1)) == AlarmDueness.Missed);
    Check("hours past it is missed", Absent(at + TimeSpan.FromHours(3)) == AlarmDueness.Missed);

    // Zero means never ring late — the setting has to actually hold.
    Check("a zero wake grace never rings late",
        Absent(at + TimeSpan.FromSeconds(1), TimeSpan.Zero) == AlarmDueness.Missed);
    Check("and still rings normally when the app was running",
        Running(at + TimeSpan.FromSeconds(1), TimeSpan.Zero) == AlarmDueness.Due);

    // Things that must never fire, however overdue.
    var off = Pending(at);
    off.IsEnabled = false;
    Check("a disabled alarm never fires, however overdue",
        AlarmScheduler.Classify(off, at - TimeSpan.FromHours(6), at + TimeSpan.FromHours(6), wake)
            == AlarmDueness.NotDue);

    var spent = Pending(at);
    spent.Outcome = AlarmOutcome.Rang;
    Check("an alarm that already rang does not ring again",
        AlarmScheduler.Classify(spent, at, at + TimeSpan.FromSeconds(1), wake) == AlarmDueness.NotDue);

    var weekly = new Alarm { Schedule = new AlarmSchedule { Kind = "weekly" } };
    Check("a schedule this build cannot read never fires",
        AlarmScheduler.Classify(weekly, at, at + TimeSpan.FromHours(1), wake) == AlarmDueness.NotDue);

    var noTime = new Alarm { Schedule = new AlarmSchedule { Kind = "once", At = null } };
    Check("a once alarm with no time never fires",
        AlarmScheduler.Classify(noTime, at, at + TimeSpan.FromHours(1), wake) == AlarmDueness.NotDue);
}

// ---- Alarms: an alarm is only ever handed out once ----
{
    // The regression that costs someone a 3am ring: Evaluate returning the same
    // overdue alarm on every tick, or the caller forgetting to spend it.
    var data = new AlarmData
    {
        LastSeen = When(2026, 9, 6, 6, 59),
        Alarms = { new Alarm { Label = "Once only", Schedule = new AlarmSchedule { At = When(2026, 9, 6, 7, 0) } } },
    };

    var wake = TimeSpan.FromMinutes(10);
    var first = AlarmScheduler.Evaluate(data, When(2026, 9, 6, 7, 0), wake);
    Check("the alarm comes up once", first.Count == 1 && first[0].How == AlarmDueness.Due);

    // What the service does with it.
    first[0].Alarm.Outcome = AlarmOutcome.Rang;
    first[0].Alarm.FiredAt = When(2026, 9, 6, 7, 0);
    data.LastSeen = When(2026, 9, 6, 7, 0);

    Check("and not again a tick later",
        AlarmScheduler.Evaluate(data, When(2026, 9, 6, 7, 1), wake).Count == 0);
    Check("nor an hour later",
        AlarmScheduler.Evaluate(data, When(2026, 9, 6, 8, 0), wake).Count == 0);
}

// ---- Alarms: how long to sleep ----
{
    var now = When(2026, 9, 6, 7, 0);

    Check("with no alarms it still wakes to keep the heartbeat going",
        AlarmScheduler.UntilNext(new AlarmData(), now) == AlarmScheduler.MaxSleep);

    var far = new AlarmData
    {
        Alarms = { new Alarm { Schedule = new AlarmSchedule { At = now.AddHours(6) } } },
    };
    Check("a distant alarm does not mean a six-hour sleep",
        AlarmScheduler.UntilNext(far, now) == AlarmScheduler.MaxSleep);

    var soon = new AlarmData
    {
        Alarms =
        {
            new Alarm { Schedule = new AlarmSchedule { At = now.AddHours(6) } },
            new Alarm { Schedule = new AlarmSchedule { At = now.AddSeconds(12) } },
        },
    };
    Check("it waits for the soonest one", AlarmScheduler.UntilNext(soon, now) == TimeSpan.FromSeconds(12));

    var overdue = new AlarmData
    {
        Alarms = { new Alarm { Schedule = new AlarmSchedule { At = now.AddMinutes(-1) } } },
    };
    Check("something already overdue means no sleep at all",
        AlarmScheduler.UntilNext(overdue, now) == TimeSpan.Zero);

    var done = new AlarmData
    {
        Alarms = { new Alarm { Schedule = new AlarmSchedule { At = now.AddSeconds(5) }, Outcome = AlarmOutcome.Rang } },
    };
    Check("a spent alarm is not waited for", AlarmScheduler.UntilNext(done, now) == AlarmScheduler.MaxSleep);
}

// ---- Alarms: turning a repeating rule into instants ----
{
    // Local times throughout, because that is what these schedules are made of:
    // "every day at 07:00" is a wall clock, not an instant.
    static DateTimeOffset Local(int y, int m, int d, int h, int min, int sec = 0)
    {
        var local = new DateTime(y, m, d, h, min, sec, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    var sevenAm = new AlarmSchedule
    {
        Kind = AlarmSchedule.DailyKind,
        TimeOfDay = new TimeSpan(7, 0, 0),
    };

    Check("a daily alarm is a schedule this build understands", sevenAm.IsSupported);
    Check("and it knows it repeats", sevenAm.Repeats);

    // ---- Where the rule starts ----
    //
    // The bug this prevents: a daily 07:00 alarm created at 06:59 has an
    // occurrence "yesterday at 07:00" as far as the arithmetic goes, and would
    // announce it as missed on its very first tick.
    var setLastNight = new AlarmSchedule
    {
        Kind = AlarmSchedule.DailyKind,
        TimeOfDay = new TimeSpan(7, 0, 0),
        Anchor = Local(2026, 9, 9, 6, 59),
    };

    Check("a repeat has nothing due before the moment it was set",
        AlarmOccurrence.LatestOnOrBefore(setLastNight, Local(2026, 9, 9, 6, 59, 30)) is null,
        $"{AlarmOccurrence.LatestOnOrBefore(setLastNight, Local(2026, 9, 9, 6, 59, 30))}");
    Check("and its first occurrence is the one after it was set, not before",
        AlarmOccurrence.Next(setLastNight, Local(2026, 9, 9, 6, 59)) == Local(2026, 9, 9, 7, 0));
    Check("while yesterday's is out of reach for good",
        AlarmOccurrence.LatestOnOrBefore(setLastNight, Local(2026, 9, 9, 6, 0)) is null);

    // Wednesday 9 September 2026, mid-morning.
    var midMorning = Local(2026, 9, 9, 10, 0);

    Check("the next daily is tomorrow morning",
        AlarmOccurrence.Next(sevenAm, midMorning) == Local(2026, 9, 10, 7, 0),
        $"{AlarmOccurrence.Next(sevenAm, midMorning)}");
    Check("and the one it is currently between is this morning",
        AlarmOccurrence.LatestOnOrBefore(sevenAm, midMorning) == Local(2026, 9, 9, 7, 0));

    // Exactly on the hour: due now, and the *next* one is tomorrow. Asking
    // "what is next" at the moment of firing must not answer with the firing.
    var onTheDot = Local(2026, 9, 9, 7, 0);
    Check("an occurrence exactly now counts as due now",
        AlarmOccurrence.LatestOnOrBefore(sevenAm, onTheDot) == onTheDot);
    Check("while the next one is a whole day later",
        AlarmOccurrence.Next(sevenAm, onTheDot) == Local(2026, 9, 10, 7, 0));

    // ---- Weekly ----
    var weekdays = new AlarmSchedule
    {
        Kind = AlarmSchedule.WeeklyKind,
        TimeOfDay = new TimeSpan(8, 0, 0),
        Days = new List<int> { 1, 2, 3, 4, 5 },
    };

    // Friday 11 September 2026, after the alarm. The next is Monday, not
    // Saturday — the weekend is skipped rather than shifted onto.
    var fridayEvening = Local(2026, 9, 11, 18, 0);
    Check("a weekday alarm skips the weekend",
        AlarmOccurrence.Next(weekdays, fridayEvening) == Local(2026, 9, 14, 8, 0),
        $"{AlarmOccurrence.Next(weekdays, fridayEvening)}");

    // Asked on the Sunday, the most recent one is still the Friday.
    Check("and looks back past it too",
        AlarmOccurrence.LatestOnOrBefore(weekdays, Local(2026, 9, 13, 12, 0))
            == Local(2026, 9, 11, 8, 0));

    var noDays = new AlarmSchedule
    {
        Kind = AlarmSchedule.WeeklyKind,
        TimeOfDay = new TimeSpan(8, 0, 0),
        Days = new List<int>(),
    };
    // Never read as "every day". An alarm with no days chosen is an unfinished
    // one, and guessing would make it go off seven times as often as asked.
    Check("a weekly alarm with no days chosen never fires", !noDays.IsSupported
        && AlarmOccurrence.Next(noDays, midMorning) is null);

    // ---- Interval ----
    var everyThreeHours = new AlarmSchedule
    {
        Kind = AlarmSchedule.IntervalKind,
        EveryMinutes = 180,
        Anchor = Local(2026, 9, 9, 6, 0),
    };

    Check("an interval counts from its anchor",
        AlarmOccurrence.Next(everyThreeHours, Local(2026, 9, 9, 10, 0))
            == Local(2026, 9, 9, 12, 0));

    // The anchor is the starting line, not the first bell. This is the whole of
    // the reported bug: choosing "at intervals" set the anchor to now, the
    // anchor counted as an occurrence, and the alarm went off the instant it was
    // configured — and again on every change to the number.
    Check("an interval alarm does not go off the moment it is set",
        AlarmOccurrence.LatestOnOrBefore(everyThreeHours, Local(2026, 9, 9, 6, 0)) is null);
    Check("its first ring is one whole gap after the anchor",
        AlarmOccurrence.Next(everyThreeHours, Local(2026, 9, 9, 6, 0)) == Local(2026, 9, 9, 9, 0),
        $"{AlarmOccurrence.Next(everyThreeHours, Local(2026, 9, 9, 6, 0))}");
    Check("and asking from before the anchor gives that same first ring",
        AlarmOccurrence.Next(everyThreeHours, Local(2026, 9, 9, 5, 0)) == Local(2026, 9, 9, 9, 0),
        $"{AlarmOccurrence.Next(everyThreeHours, Local(2026, 9, 9, 5, 0))}");
    Check("nothing is due a minute before that first ring either",
        AlarmOccurrence.LatestOnOrBefore(everyThreeHours, Local(2026, 9, 9, 8, 59)) is null);
    Check("while on the hour itself it is due",
        AlarmOccurrence.LatestOnOrBefore(everyThreeHours, Local(2026, 9, 9, 9, 0))
            == Local(2026, 9, 9, 9, 0));
    Check("nothing is due before the anchor at all",
        AlarmOccurrence.LatestOnOrBefore(everyThreeHours, Local(2026, 9, 9, 5, 0)) is null);
    Check("an interval alarm with no gap is not a schedule",
        !new AlarmSchedule { Kind = AlarmSchedule.IntervalKind, EveryMinutes = 0,
            Anchor = midMorning }.IsSupported);

    // ---- The property the whole design was chosen for ----
    //
    // A daily alarm is a wall clock, and must stay one. This is the reason the
    // schedule is a rule that is never rewritten: an alarm that advanced itself
    // by twenty-four hours would drift by an hour at a daylight-saving boundary
    // and stay drifted for six months.
    var drifted = 0;
    var walk = Local(2026, 1, 1, 0, 0);

    for (var day = 0; day < 400; day++)
    {
        if (AlarmOccurrence.Next(sevenAm, walk) is not { } occurrence) break;

        if (occurrence.ToLocalTime().TimeOfDay != new TimeSpan(7, 0, 0)) drifted++;

        walk = occurrence;
    }

    Check("a daily alarm is 07:00 on every one of 400 consecutive days",
        drifted == 0, $"{drifted} days landed at the wrong time");

    // And specifically across a real transition, if this machine's timezone has
    // one. Reported rather than skipped silently, so a green run on a machine in
    // UTC does not look like it proved something it could not.
    var transition = Enumerable.Range(0, 400)
        .Select(d => Local(2026, 1, 1, 12, 0).AddDays(d))
        .FirstOrDefault(d => TimeZoneInfo.Local.GetUtcOffset(d.LocalDateTime)
            != TimeZoneInfo.Local.GetUtcOffset(d.LocalDateTime.AddDays(1)));

    if (transition == default)
    {
        Check("this machine's timezone has no daylight saving, so that case is untested",
            true, TimeZoneInfo.Local.Id);
    }
    else
    {
        var before = AlarmOccurrence.LatestOnOrBefore(sevenAm, transition)!.Value;
        var after = AlarmOccurrence.Next(sevenAm, before)!.Value;

        Check("across a clock change the alarm still reads 07:00 both days",
            before.ToLocalTime().TimeOfDay == new TimeSpan(7, 0, 0)
            && after.ToLocalTime().TimeOfDay == new TimeSpan(7, 0, 0),
            $"{before:o} then {after:o}");

        // The two are an hour apart in real time, which is exactly what adding
        // twenty-four hours to the stored instant would have got wrong.
        Check("and the gap between them is not twenty-four hours, which is the point",
            after - before != TimeSpan.FromHours(24),
            $"{(after - before).TotalHours} h across {TimeZoneInfo.Local.Id}");
    }
}

// ---- Alarms: an interval that starts at a chosen time ----
{
    static DateTimeOffset Local(int y, int m, int d, int h, int min)
    {
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    var eight = Local(2026, 9, 9, 8, 0);
    var three = TimeSpan.FromHours(3);

    AlarmSchedule From(DateTimeOffset start, DateTimeOffset setAt) => new()
    {
        Kind = AlarmSchedule.IntervalKind,
        EveryMinutes = 180,
        StartsAt = start,
        Anchor = AlarmOccurrence.IntervalAnchor(start, three, setAt),
    };

    // Set before the start: the start itself is the first ring.
    var early = From(eight, Local(2026, 9, 9, 7, 0));
    Check("set at 7:00 to start at 8:00, it first rings at 8:00",
        AlarmOccurrence.Next(early, Local(2026, 9, 9, 7, 0)) == eight,
        $"{AlarmOccurrence.Next(early, Local(2026, 9, 9, 7, 0))}");
    Check("then every three hours after",
        AlarmOccurrence.Next(early, eight) == Local(2026, 9, 9, 11, 0));
    Check("and nothing is due before the start",
        AlarmOccurrence.LatestOnOrBefore(early, Local(2026, 9, 9, 7, 59)) is null);

    // Set after: the rhythm holds, and nothing before the setting is owed.
    var late = From(eight, Local(2026, 9, 9, 10, 30));
    Check("set at 10:30 to start at 8:00, it rings next at 11:00, on the rhythm",
        AlarmOccurrence.Next(late, Local(2026, 9, 9, 10, 30)) == Local(2026, 9, 9, 11, 0),
        $"{AlarmOccurrence.Next(late, Local(2026, 9, 9, 10, 30))}");
    Check("and the 8:00 it missed by being set late is not reported",
        AlarmOccurrence.LatestOnOrBefore(late, Local(2026, 9, 9, 10, 30)) is null);

    // A gap that does not divide the day keeps its rhythm from the start.
    var five = TimeSpan.FromHours(5);
    var anchor = AlarmOccurrence.IntervalAnchor(eight, five, Local(2026, 9, 10, 9, 0));
    var fiveHourly = new AlarmSchedule { Kind = AlarmSchedule.IntervalKind, EveryMinutes = 300, Anchor = anchor };
    // 8, 13, 18, 23, then 4 and 9 the next morning — set at 9:00, the next is 14:00.
    Check("five-hourly from yesterday's 8:00, set at 9:00 today, rings next at 14:00",
        AlarmOccurrence.Next(fiveHourly, Local(2026, 9, 10, 9, 0)) == Local(2026, 9, 10, 14, 0),
        $"{AlarmOccurrence.Next(fiveHourly, Local(2026, 9, 10, 9, 0))}");

    // Exactly on the start: counted as passed, like a one-off set for now.
    Check("set at exactly the start, the first ring is one gap on",
        AlarmOccurrence.Next(From(eight, eight), eight) == Local(2026, 9, 9, 11, 0));

    // The rings come from the anchor alone, which is what keeps an older build
    // — one that has never heard of startsAt — ringing at the same times.
    var withoutStart = From(eight, Local(2026, 9, 9, 10, 30));
    withoutStart.StartsAt = null;
    {
        var a = Local(2026, 9, 9, 10, 30);
        var b = a;
        var same = true;
        for (var i = 0; i < 20; i++)
        {
            var na = AlarmOccurrence.Next(late, a);
            var nb = AlarmOccurrence.Next(withoutStart, b);
            if (na != nb) { same = false; break; }
            a = na!.Value; b = nb!.Value;
        }
        Check("without the start field, the same twenty rings — so older builds ring in rhythm too", same);
    }

    Check("the rule says where it starts",
        AlarmSummary.RecurrenceText(late) == $"Every 3 hours from {eight.ToLocalTime():h:mm tt}",
        AlarmSummary.RecurrenceText(late));
}

// ---- Alarms: every few weeks ----
{
    static DateTimeOffset Local(int y, int m, int d, int h, int min)
    {
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    // Thursday 26 November 2026 starts it; set on the Tuesday before.
    AlarmSchedule EveryThird(DateOnly from) => new()
    {
        Kind = AlarmSchedule.WeeklyKind,
        TimeOfDay = new TimeSpan(7, 0, 0),
        Days = new List<int> { (int)DayOfWeek.Thursday },
        EveryWeeks = 3,
        WeeksFrom = from,
        Anchor = Local(2026, 11, 24, 9, 0),
    };

    var bins = EveryThird(new DateOnly(2026, 11, 26));
    Check("every three weeks is a schedule this build understands", bins.IsSupported && bins.Repeats);
    Check("the first is the Thursday it starts on",
        AlarmOccurrence.Next(bins, Local(2026, 11, 24, 10, 0)) == Local(2026, 11, 26, 7, 0),
        $"{AlarmOccurrence.Next(bins, Local(2026, 11, 24, 10, 0))}");
    Check("then three weeks on, skipping the two Thursdays between",
        AlarmOccurrence.Next(bins, Local(2026, 11, 26, 7, 0)) == Local(2026, 12, 17, 7, 0),
        $"{AlarmOccurrence.Next(bins, Local(2026, 11, 26, 7, 0))}");
    Check("and across the new year",
        AlarmOccurrence.Next(bins, Local(2026, 12, 17, 7, 0)) == Local(2027, 1, 7, 7, 0),
        $"{AlarmOccurrence.Next(bins, Local(2026, 12, 17, 7, 0))}");
    Check("looking back from an off week finds the last on week",
        AlarmOccurrence.LatestOnOrBefore(bins, Local(2026, 12, 10, 12, 0)) == Local(2026, 11, 26, 7, 0),
        $"{AlarmOccurrence.LatestOnOrBefore(bins, Local(2026, 12, 10, 12, 0))}");
    Check("and counting over six weeks finds two, not six",
        AlarmOccurrence.CountBetween(bins, Local(2026, 11, 24, 9, 0), Local(2027, 1, 6, 0, 0)) == 2,
        $"{AlarmOccurrence.CountBetween(bins, Local(2026, 11, 24, 9, 0), Local(2027, 1, 6, 0, 0))}");

    {
        var at = Local(2026, 11, 24, 9, 0);
        var problems = new List<string>();

        for (var i = 0; i < 30; i++)
        {
            if (AlarmOccurrence.Next(bins, at) is not { } next) { problems.Add("ran out"); break; }

            var day = next.ToLocalTime().Date;
            if (day.DayOfWeek != DayOfWeek.Thursday || (day - new DateTime(2026, 11, 26)).Days != 21 * i
                || next.ToLocalTime().TimeOfDay != new TimeSpan(7, 0, 0))
                problems.Add($"{i}: {next.ToLocalTime():ddd yyyy-MM-dd HH:mm}");

            at = next;
        }

        Check("30 in a row: each a Thursday at 07:00, exactly three weeks apart",
            problems.Count == 0, string.Join("; ", problems));
    }

    // The start fixes the phase even when it is in the past. Two alarms set on
    // the same day, one counting from 15 October and one from 22 October, are on
    // different weeks — the start is not just "from now".
    Check("a cycle that began in October lands where it would have",
        AlarmOccurrence.Next(EveryThird(new DateOnly(2026, 10, 15)), Local(2026, 11, 24, 10, 0))
            == Local(2026, 11, 26, 7, 0),
        $"{AlarmOccurrence.Next(EveryThird(new DateOnly(2026, 10, 15)), Local(2026, 11, 24, 10, 0))}");
    Check("and one a week later in October lands a week later now",
        AlarmOccurrence.Next(EveryThird(new DateOnly(2026, 10, 22)), Local(2026, 11, 24, 10, 0))
            == Local(2026, 12, 3, 7, 0),
        $"{AlarmOccurrence.Next(EveryThird(new DateOnly(2026, 10, 22)), Local(2026, 11, 24, 10, 0))}");

    // Several days share one cycle: an "on" week rings on all of them. Started
    // on a Thursday, so that week's Monday is before the start and does not.
    var monThu = new AlarmSchedule
    {
        Kind = AlarmSchedule.WeeklyKind,
        TimeOfDay = new TimeSpan(7, 0, 0),
        Days = new List<int> { (int)DayOfWeek.Monday, (int)DayOfWeek.Thursday },
        EveryWeeks = 2,
        WeeksFrom = new DateOnly(2026, 11, 26),
        Anchor = Local(2026, 11, 20, 0, 0),
    };
    {
        var seen = new List<string>();
        var at = Local(2026, 11, 20, 0, 0);

        for (var i = 0; i < 4; i++)
        {
            if (AlarmOccurrence.Next(monThu, at) is not { } next) break;
            seen.Add(next.ToLocalTime().ToString("MM-dd"));
            at = next;
        }

        Check("every other week on Monday and Thursday rings both days of an on week, from the start",
            string.Join(",", seen) == "11-26,12-07,12-10,12-21", string.Join(",", seen));
    }

    Check("skipping weeks without a start is not a schedule",
        !new AlarmSchedule { Kind = AlarmSchedule.WeeklyKind, TimeOfDay = TimeSpan.Zero,
            Days = new List<int> { 4 }, EveryWeeks = 3 }.IsSupported);
    Check("nor is more than a year between",
        !new AlarmSchedule { Kind = AlarmSchedule.WeeklyKind, TimeOfDay = TimeSpan.Zero,
            Days = new List<int> { 4 }, EveryWeeks = 53, WeeksFrom = new DateOnly(2026, 11, 26) }.IsSupported);
    Check("while every one week needs no start, as before",
        new AlarmSchedule { Kind = AlarmSchedule.WeeklyKind, TimeOfDay = TimeSpan.Zero,
            Days = new List<int> { 4 }, EveryWeeks = 1 }.IsSupported);

    // The longest gap still finds its next one: the walk has to cover a year.
    var yearly52 = EveryThird(new DateOnly(2026, 11, 26));
    yearly52.EveryWeeks = 52;
    Check("fifty-two weeks apart still finds the next",
        AlarmOccurrence.Next(yearly52, Local(2026, 11, 26, 7, 0)) == Local(2027, 11, 25, 7, 0),
        $"{AlarmOccurrence.Next(yearly52, Local(2026, 11, 26, 7, 0))}");
    Check("and looks back that far",
        AlarmOccurrence.LatestOnOrBefore(yearly52, Local(2027, 11, 24, 7, 0)) == Local(2026, 11, 26, 7, 0),
        $"{AlarmOccurrence.LatestOnOrBefore(yearly52, Local(2027, 11, 24, 7, 0))}");

    Check("it reads as the gap and the day",
        AlarmSummary.RecurrenceText(bins) == "Every 3 weeks on Thu", AlarmSummary.RecurrenceText(bins));
    var fortnightWeekdays = new AlarmSchedule
    {
        Kind = AlarmSchedule.WeeklyKind, TimeOfDay = TimeSpan.Zero,
        Days = new List<int> { 1, 2, 3, 4, 5 }, EveryWeeks = 2, WeeksFrom = new DateOnly(2026, 11, 23),
    };
    Check("and a named set keeps its name, lower-cased mid-sentence",
        AlarmSummary.RecurrenceText(fortnightWeekdays) == "Every 2 weeks on weekdays",
        AlarmSummary.RecurrenceText(fortnightWeekdays));

    var dir = Path.Combine(root, "alarms-weeks");
    Directory.CreateDirectory(dir);
    var weekStore = new AlarmStore(dir);
    weekStore.Current.Alarms.Add(new Alarm { Label = "Bins", Schedule = bins });
    weekStore.Current.Alarms.Add(new Alarm { Label = "Plain", Schedule = new AlarmSchedule
        { Kind = AlarmSchedule.WeeklyKind, TimeOfDay = TimeSpan.Zero, Days = new List<int> { 1 } } });
    weekStore.Save();

    var raw = File.ReadAllText(Path.Combine(dir, "alarms.json"));
    var back = new AlarmStore(dir).Current.Alarms;
    Check("the gap and its start come back as they went",
        back[0].Schedule is { EveryWeeks: 3 } && back[0].Schedule.WeeksFrom == new DateOnly(2026, 11, 26),
        raw);
    // Null rather than 1: the store writes every field, and an ordinary weekly
    // alarm should carry exactly what one written before this existed would
    // read as — no gap at all.
    Check("and an ordinary weekly alarm stores no gap and no start",
        raw.Split("\"Plain\"")[1] is var plain && plain.Contains("\"everyWeeks\": null")
            && plain.Contains("\"weeksFrom\": null"),
        raw);
}

// ---- Alarms: monthly rules, and rules that end ----
{
    static DateTimeOffset Local(int y, int m, int d, int h, int min, int sec = 0)
    {
        var local = new DateTime(y, m, d, h, min, sec, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    // ---- On a date ----
    var fourteenth = new AlarmSchedule
    {
        Kind = AlarmSchedule.MonthlyKind,
        TimeOfDay = new TimeSpan(8, 0, 0),
        DayOfMonth = 14,
        Anchor = Local(2026, 9, 1, 0, 0),
    };

    Check("a monthly alarm is a schedule this build understands",
        fourteenth.IsKnownKind && fourteenth.IsSupported && fourteenth.Repeats && fourteenth.HasTimeOfDay);
    Check("the next one is the 14th of this month",
        AlarmOccurrence.Next(fourteenth, Local(2026, 9, 9, 10, 0)) == Local(2026, 9, 14, 8, 0),
        $"{AlarmOccurrence.Next(fourteenth, Local(2026, 9, 9, 10, 0))}");
    Check("and from the moment it fires, the 14th of next month",
        AlarmOccurrence.Next(fourteenth, Local(2026, 9, 14, 8, 0)) == Local(2026, 10, 14, 8, 0),
        $"{AlarmOccurrence.Next(fourteenth, Local(2026, 9, 14, 8, 0))}");
    Check("looking back from the start of October finds September's",
        AlarmOccurrence.LatestOnOrBefore(fourteenth, Local(2026, 10, 1, 9, 0)) == Local(2026, 9, 14, 8, 0));
    Check("and nothing before the rule began",
        AlarmOccurrence.LatestOnOrBefore(fourteenth, Local(2026, 9, 13, 9, 0)) is null);

    // The 31st falls in only seven months. Each of the other five must still
    // have one, on its last day — a run of 24 that skipped any month would show
    // up as two occurrences a month apart in the wrong months.
    var thirtyFirst = new AlarmSchedule
    {
        Kind = AlarmSchedule.MonthlyKind,
        TimeOfDay = new TimeSpan(9, 0, 0),
        DayOfMonth = 31,
        Anchor = Local(2026, 9, 1, 0, 0),
    };

    Check("the 31st in a thirty-day month is the 30th",
        AlarmOccurrence.Next(thirtyFirst, Local(2026, 9, 1, 0, 0)) == Local(2026, 9, 30, 9, 0),
        $"{AlarmOccurrence.Next(thirtyFirst, Local(2026, 9, 1, 0, 0))}");
    Check("and in February, the 28th",
        AlarmOccurrence.Next(thirtyFirst, Local(2027, 2, 1, 0, 0)) == Local(2027, 2, 28, 9, 0),
        $"{AlarmOccurrence.Next(thirtyFirst, Local(2027, 2, 1, 0, 0))}");
    Check("or the 29th in a leap year",
        AlarmOccurrence.Next(thirtyFirst, Local(2028, 2, 1, 0, 0)) == Local(2028, 2, 29, 9, 0),
        $"{AlarmOccurrence.Next(thirtyFirst, Local(2028, 2, 1, 0, 0))}");
    Check("while a 31-day month gets the 31st itself",
        AlarmOccurrence.Next(thirtyFirst, Local(2026, 10, 1, 0, 0)) == Local(2026, 10, 31, 9, 0));

    {
        var walkAt = Local(2026, 9, 1, 0, 0);
        var problems = new List<string>();

        for (var i = 0; i < 24; i++)
        {
            if (AlarmOccurrence.Next(thirtyFirst, walkAt) is not { } at) { problems.Add($"none after {walkAt}"); break; }

            var local = at.ToLocalTime();
            var expected = new DateTime(2026, 9, 1).AddMonths(i);
            var lastDay = DateTime.DaysInMonth(expected.Year, expected.Month);

            if (local.Year != expected.Year || local.Month != expected.Month || local.Day != lastDay
                || local.TimeOfDay != new TimeSpan(9, 0, 0))
                problems.Add($"{i}: {local:yyyy-MM-dd HH:mm}");

            walkAt = at;
        }

        Check("24 months of the 31st, one in every month, each on its last day",
            problems.Count == 0, string.Join("; ", problems));
    }

    var lastDayOf = new AlarmSchedule
    {
        Kind = AlarmSchedule.MonthlyKind,
        TimeOfDay = new TimeSpan(18, 0, 0),
        DayOfMonth = AlarmSchedule.Last,
    };
    Check("the last day of November 2026 is the 30th",
        AlarmOccurrence.Next(lastDayOf, Local(2026, 11, 24, 12, 0)) == Local(2026, 11, 30, 18, 0));

    Check("a day of 0 is not a schedule",
        !new AlarmSchedule { Kind = AlarmSchedule.MonthlyKind, TimeOfDay = TimeSpan.Zero, DayOfMonth = 0 }.IsSupported);
    Check("nor is a 32nd",
        !new AlarmSchedule { Kind = AlarmSchedule.MonthlyKind, TimeOfDay = TimeSpan.Zero, DayOfMonth = 32 }.IsSupported);
    Check("nor a monthly alarm with no day at all",
        !new AlarmSchedule { Kind = AlarmSchedule.MonthlyKind, TimeOfDay = TimeSpan.Zero }.IsSupported);

    // ---- On a weekday ----
    AlarmSchedule Nth(int week, DayOfWeek day) => new()
    {
        Kind = AlarmSchedule.MonthlyWeekdayKind,
        TimeOfDay = new TimeSpan(17, 0, 0),
        Week = week,
        Weekday = (int)day,
    };

    var lastFriday = Nth(AlarmSchedule.Last, DayOfWeek.Friday);
    Check("the last Friday of September 2026 is the 25th",
        AlarmOccurrence.Next(lastFriday, Local(2026, 9, 1, 0, 0)) == Local(2026, 9, 25, 17, 0),
        $"{AlarmOccurrence.Next(lastFriday, Local(2026, 9, 1, 0, 0))}");
    Check("and of October, the 30th",
        AlarmOccurrence.Next(lastFriday, Local(2026, 9, 25, 17, 0)) == Local(2026, 10, 30, 17, 0),
        $"{AlarmOccurrence.Next(lastFriday, Local(2026, 9, 25, 17, 0))}");
    Check("looking back from 1 November finds 30 October",
        AlarmOccurrence.LatestOnOrBefore(lastFriday, Local(2026, 11, 1, 0, 0)) == Local(2026, 10, 30, 17, 0));

    // The edges an off-by-a-week gets wrong: a month that starts on the day
    // asked for, and one that ends on it.
    Check("the first Tuesday of September 2026 is the 1st itself",
        AlarmOccurrence.Next(Nth(1, DayOfWeek.Tuesday), Local(2026, 8, 31, 0, 0)) == Local(2026, 9, 1, 17, 0),
        $"{AlarmOccurrence.Next(Nth(1, DayOfWeek.Tuesday), Local(2026, 8, 31, 0, 0))}");
    Check("the last Monday of November 2026 is the 30th itself",
        AlarmOccurrence.Next(Nth(AlarmSchedule.Last, DayOfWeek.Monday), Local(2026, 11, 1, 0, 0)) == Local(2026, 11, 30, 17, 0),
        $"{AlarmOccurrence.Next(Nth(AlarmSchedule.Last, DayOfWeek.Monday), Local(2026, 11, 1, 0, 0))}");
    Check("the last Sunday of November 2026 is the 29th, the day before",
        AlarmOccurrence.Next(Nth(AlarmSchedule.Last, DayOfWeek.Sunday), Local(2026, 11, 1, 0, 0)) == Local(2026, 11, 29, 17, 0));
    Check("the first Monday of September 2026 is the 7th",
        AlarmOccurrence.Next(Nth(1, DayOfWeek.Monday), Local(2026, 9, 1, 0, 0)) == Local(2026, 9, 7, 17, 0));
    Check("the fourth Tuesday of November 2026 is the 24th",
        AlarmOccurrence.Next(Nth(4, DayOfWeek.Tuesday), Local(2026, 11, 1, 0, 0)) == Local(2026, 11, 24, 17, 0));

    {
        var walkAt = Local(2026, 1, 1, 0, 0);
        var problems = new List<string>();

        for (var i = 0; i < 24; i++)
        {
            if (AlarmOccurrence.Next(lastFriday, walkAt) is not { } at) { problems.Add("ran out"); break; }

            var local = at.ToLocalTime();
            var expected = new DateTime(2026, 1, 1).AddMonths(i);

            if (local.DayOfWeek != DayOfWeek.Friday || local.Month != expected.Month
                || local.Day + 7 <= DateTime.DaysInMonth(local.Year, local.Month))
                problems.Add($"{i}: {local:ddd yyyy-MM-dd}");

            walkAt = at;
        }

        Check("24 months of the last Friday: a Friday, in every month, in its final week",
            problems.Count == 0, string.Join("; ", problems));
    }

    Check("a fifth week is not offered, so it is not a schedule",
        !new AlarmSchedule { Kind = AlarmSchedule.MonthlyWeekdayKind, TimeOfDay = TimeSpan.Zero,
            Week = 5, Weekday = 1 }.IsSupported);
    Check("nor is an eighth day of the week",
        !new AlarmSchedule { Kind = AlarmSchedule.MonthlyWeekdayKind, TimeOfDay = TimeSpan.Zero,
            Week = 1, Weekday = 7 }.IsSupported);

    // ---- Ending ----
    var untilFriday = new AlarmSchedule
    {
        Kind = AlarmSchedule.DailyKind,
        TimeOfDay = new TimeSpan(7, 0, 0),
        Anchor = Local(2026, 9, 9, 0, 0),
        Until = new DateOnly(2026, 9, 11),
    };

    Check("on its last day it still goes off — the end date is inclusive",
        AlarmOccurrence.Next(untilFriday, Local(2026, 9, 11, 6, 0)) == Local(2026, 9, 11, 7, 0));
    Check("and after that there is no next one",
        AlarmOccurrence.Next(untilFriday, Local(2026, 9, 11, 7, 0)) is null,
        $"{AlarmOccurrence.Next(untilFriday, Local(2026, 9, 11, 7, 0))}");
    Check("long after, the latest one is still the last that was due, not none and not today's",
        AlarmOccurrence.LatestOnOrBefore(untilFriday, Local(2026, 9, 20, 9, 0)) == Local(2026, 9, 11, 7, 0),
        $"{AlarmOccurrence.LatestOnOrBefore(untilFriday, Local(2026, 9, 20, 9, 0))}");
    Check("and counting stops at the end: three mornings, not three weeks",
        AlarmOccurrence.CountBetween(untilFriday, Local(2026, 9, 9, 0, 0), Local(2026, 9, 30, 0, 0)) == 3,
        $"{AlarmOccurrence.CountBetween(untilFriday, Local(2026, 9, 9, 0, 0), Local(2026, 9, 30, 0, 0))}");
    Check("it has not ended a minute before its last ring",
        !AlarmOccurrence.HasEnded(untilFriday, Local(2026, 9, 11, 6, 59)));
    Check("and has once that ring is due",
        AlarmOccurrence.HasEnded(untilFriday, Local(2026, 9, 11, 7, 0)));

    // An interval can run right up to midnight, and no further: inclusive of the
    // whole last day, exclusive of the next one's first instant.
    var sixHourly = new AlarmSchedule
    {
        Kind = AlarmSchedule.IntervalKind,
        EveryMinutes = 360,
        Anchor = Local(2026, 9, 11, 0, 0),
        Until = new DateOnly(2026, 9, 11),
    };
    Check("an interval goes off through its last day",
        AlarmOccurrence.Next(sixHourly, Local(2026, 9, 11, 12, 0)) == Local(2026, 9, 11, 18, 0));
    Check("but not at the midnight that ends it",
        AlarmOccurrence.Next(sixHourly, Local(2026, 9, 11, 18, 0)) is null,
        $"{AlarmOccurrence.Next(sixHourly, Local(2026, 9, 11, 18, 0))}");

    // Ended before it began: an end date that is still to come, but before the
    // rule's first occurrence. The date being in the future must not read as
    // "not ended".
    var tooSoon = new AlarmSchedule
    {
        Kind = AlarmSchedule.MonthlyKind,
        TimeOfDay = new TimeSpan(8, 0, 0),
        DayOfMonth = 28,
        Anchor = Local(2026, 9, 3, 9, 0),
        Until = new DateOnly(2026, 9, 20),
    };
    Check("an end before the first occurrence has ended already, though its date is ahead",
        AlarmOccurrence.HasEnded(tooSoon, Local(2026, 9, 3, 9, 0)));

    // Nothing to end on a one-off — it ends by going off. A stray value on one
    // must not stop it.
    var strayEnd = new AlarmSchedule
    {
        At = Local(2026, 9, 15, 7, 0),
        Until = new DateOnly(2026, 9, 10),
    };
    Check("an end date means nothing to a one-off",
        AlarmOccurrence.Next(strayEnd, Local(2026, 9, 9, 0, 0)) == Local(2026, 9, 15, 7, 0)
        && !AlarmOccurrence.HasEnded(strayEnd, Local(2026, 9, 9, 0, 0)));

    // ---- In words ----
    Check("the 14th reads as one",
        AlarmSummary.RecurrenceText(fourteenth) == "Monthly on the 14th", AlarmSummary.RecurrenceText(fourteenth));
    Check("the last day reads as one",
        AlarmSummary.RecurrenceText(lastDayOf) == "Last day of the month", AlarmSummary.RecurrenceText(lastDayOf));
    Check("the last Friday reads as one",
        AlarmSummary.RecurrenceText(lastFriday) == "Last Friday of the month", AlarmSummary.RecurrenceText(lastFriday));
    Check("ordinals get their teens right",
        string.Join(",", new[] { 1, 2, 3, 4, 11, 12, 13, 21, 22, 23, 31 }.Select(AlarmSummary.Ordinal))
            == "1st,2nd,3rd,4th,11th,12th,13th,21st,22nd,23rd,31st",
        string.Join(",", new[] { 1, 2, 3, 4, 11, 12, 13, 21, 22, 23, 31 }.Select(AlarmSummary.Ordinal)));

    var endsThisYear = new DateOnly(DateTime.Today.Year, 12, 18);
    var withEnd = new AlarmSchedule
    {
        Kind = AlarmSchedule.WeeklyKind,
        TimeOfDay = new TimeSpan(8, 0, 0),
        Days = new List<int> { 1, 2, 3, 4, 5 },
        Until = endsThisYear,
    };
    Check("an end date is part of the rule's words",
        AlarmSummary.RecurrenceText(withEnd) == "Weekdays until 18 Dec", AlarmSummary.RecurrenceText(withEnd));
    withEnd.Until = endsThisYear.AddYears(1);
    Check("with the year when it is not this one",
        AlarmSummary.RecurrenceText(withEnd) == $"Weekdays until 18 Dec {endsThisYear.Year + 1}",
        AlarmSummary.RecurrenceText(withEnd));

    // An ended alarm is finished, not broken: "Ended", never "Never".
    var ended = new Alarm
    {
        Schedule = new AlarmSchedule
        {
            Kind = AlarmSchedule.DailyKind,
            TimeOfDay = new TimeSpan(7, 0, 0),
            Anchor = DateTimeOffset.Now.AddDays(-10),
            Until = DateOnly.FromDateTime(DateTime.Today.AddDays(-2)),
        },
    };
    Check("an ended alarm says so",
        AlarmSummary.StateText(ended) == "Ended", AlarmSummary.StateText(ended));
    Check("and its switch would refuse, naming the end date",
        AlarmSummary.WhyCannotArm(ended.Schedule, DateTimeOffset.Now) == AlarmSummary.EndPassed);
    Check("a running repeat's switch would not",
        AlarmSummary.WhyCannotArm(fourteenth, Local(2026, 9, 9, 0, 0)) is null);

    // ---- On disk ----
    var dir = Path.Combine(root, "alarms-monthly");
    Directory.CreateDirectory(dir);
    {
        var monthStore = new AlarmStore(dir);
        monthStore.Current.Alarms.Add(new Alarm { Label = "Rent", Schedule = thirtyFirst });
        monthStore.Current.Alarms.Add(new Alarm { Label = "Drinks", Schedule = lastFriday });
        monthStore.Current.Alarms.Add(new Alarm { Label = "Course", Schedule = untilFriday });
        Check("monthly alarms save", monthStore.Save());

        var raw = File.ReadAllText(Path.Combine(dir, "alarms.json"));
        Check("the end date is written as a plain date",
            raw.Contains("\"until\": \"2026-09-11\""), raw);
        Check("the last week is written as -1",
            raw.Contains("\"week\": -1"), raw);

        var back = new AlarmStore(dir).Current.Alarms;
        Check("and come back as they went",
            back.Count == 3
            && back[0].Schedule is { Kind: AlarmSchedule.MonthlyKind, DayOfMonth: 31 }
            && back[1].Schedule is { Kind: AlarmSchedule.MonthlyWeekdayKind, Week: AlarmSchedule.Last, Weekday: 5 }
            && back[2].Schedule.Until == new DateOnly(2026, 9, 11),
            string.Join(" | ", back.Select(a => $"{a.Schedule.Kind} {a.Schedule.DayOfMonth} {a.Schedule.Week} {a.Schedule.Weekday} {a.Schedule.Until}")));
        Check("with nothing left over as unknown",
            back.All(a => a.Schedule.Extra is null or { Count: 0 }));
    }

    // ---- The service: the last ring switches it off ----
    {
        var svcDir = Path.Combine(root, "alarms-ending-service");
        Directory.CreateDirectory(svcDir);

        var delivered = new List<(string Label, bool Late)>();
        var endStore = new AlarmStore(svcDir);
        endStore.Current.Alarms.Add(new Alarm { Label = "Course", Schedule = new AlarmSchedule
        {
            Kind = AlarmSchedule.DailyKind,
            TimeOfDay = new TimeSpan(7, 0, 0),
            Anchor = Local(2026, 9, 9, 0, 0),
            Until = new DateOnly(2026, 9, 11),
        }});
        endStore.Save();

        using (var svc = new AlarmService(new AlarmStore(svcDir), new CountingDelivery(delivered), () => TimeSpan.FromMinutes(10)))
        {
            svc.Tick(Local(2026, 9, 10, 6, 59));
            svc.Tick(Local(2026, 9, 10, 7, 0));
            Check("a ring before the last leaves it switched on",
                delivered.Count == 1 && svc.Data.Alarms[0].IsEnabled, $"{delivered.Count}");

            svc.Tick(Local(2026, 9, 11, 6, 59));
            svc.Tick(Local(2026, 9, 11, 7, 0));
            Check("the last ring still rings",
                delivered.Count == 2, $"{delivered.Count}");
            Check("and switches it off, the way a one-off goes off",
                !svc.Data.Alarms[0].IsEnabled);

            svc.Tick(Local(2026, 9, 12, 7, 0));
            Check("nothing the morning after", delivered.Count == 2, $"{delivered.Count}");
        }

        // Away across the end: the unheard final mornings are reported, counted
        // only up to the end, and the alarm still switches off. This is the case
        // that needs the latest occurrence to stop at the end rather than run on
        // to today.
        var awayDir = Path.Combine(root, "alarms-ending-away");
        Directory.CreateDirectory(awayDir);
        var awayStore = new AlarmStore(awayDir);
        awayStore.Current.Alarms.Add(new Alarm { Label = "Course", Schedule = new AlarmSchedule
        {
            Kind = AlarmSchedule.DailyKind,
            TimeOfDay = new TimeSpan(7, 0, 0),
            Anchor = Local(2026, 9, 9, 0, 0),
            Until = new DateOnly(2026, 9, 11),
        }});
        awayStore.Current.LastSeen = Local(2026, 9, 9, 8, 0);
        awayStore.Save();

        delivered.Clear();
        using (var svc = new AlarmService(new AlarmStore(awayDir), new CountingDelivery(delivered), () => TimeSpan.FromMinutes(10)))
        {
            svc.Tick(Local(2026, 9, 20, 9, 0));
            var a = svc.Data.Alarms[0];

            Check("coming back after the end makes no noise", delivered.Count == 0, $"{delivered.Count}");
            Check("reports the last morning it was due",
                a.MissedAt == Local(2026, 9, 11, 7, 0), $"{a.MissedAt}");
            Check("counts the two it went through, not the eleven since",
                a.MissedCount == 2, $"{a.MissedCount}");
            Check("and is switched off", !a.IsEnabled);
            Check("reading Ended beside the missed report",
                AlarmSummary.RecurrenceText(a.Schedule).StartsWith("Every day until"),
                AlarmSummary.RecurrenceText(a.Schedule));
        }
    }
}

// ---- Alarms: a repeating alarm rings once per occurrence, not once per tick ----
{
    static DateTimeOffset Local(int y, int m, int d, int h, int min)
    {
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    var seven = Local(2026, 9, 9, 7, 0);
    var justBefore = seven.AddMinutes(-1);

    var daily = new Alarm
    {
        Label = "Take pills",
        Schedule = new AlarmSchedule
        {
            Kind = AlarmSchedule.DailyKind,
            TimeOfDay = new TimeSpan(7, 0, 0),

            // Set when the alarm is, as the screen does it. Without this the
            // rule reaches back before the alarm existed, and its very first
            // tick announces yesterday's 07:00 as missed — a brand-new alarm
            // reporting that it failed to go off on a day it was not there for.
            Anchor = justBefore,
        },
    };

    Check("a daily alarm is not due a minute early",
        AlarmScheduler.Classify(daily, justBefore, justBefore, TimeSpan.Zero) == AlarmDueness.NotDue);

    Check("it is due on the hour",
        AlarmScheduler.Classify(daily, justBefore, seven, TimeSpan.Zero) == AlarmDueness.Due);

    // Recording the occurrence is what the service does, and what makes it
    // spent — for this occurrence only.
    daily.Outcome = AlarmOutcome.Rang;
    daily.FiredAt = seven;

    // The guard that matters. Without it this rings again on every tick from
    // seven o'clock until somebody turns it off.
    var stillRinging = 0;
    for (var minute = 0; minute < 120; minute++)
    {
        var t = seven.AddMinutes(minute);
        if (AlarmScheduler.Classify(daily, t, t, TimeSpan.Zero) != AlarmDueness.NotDue) stillRinging++;
    }

    Check("and does not go off again for the rest of the morning",
        stillRinging == 0, $"{stillRinging} further rings");

    // But it is emphatically not finished.
    var tomorrow = Local(2026, 9, 10, 7, 0);
    Check("it goes off again the next day",
        AlarmScheduler.Classify(daily, tomorrow, tomorrow, TimeSpan.Zero) == AlarmDueness.Due);

    Check("and the scheduler waits for that rather than sleeping through it",
        AlarmScheduler.UntilNext(new AlarmData { Alarms = { daily } }, seven.AddHours(1))
            == AlarmScheduler.MaxSleep);

    // ---- Choosing "at intervals" must not set the alarm off ----
    //
    // Reported from the real app: picking the mode rang the alarm immediately,
    // and so did every change to the number of minutes. Both write the anchor as
    // "now" and re-arm, so both landed on an occurrence at the anchor.
    {
        var justSet = Local(2026, 9, 9, 14, 30);

        var interval = new Alarm
        {
            Label = "Stretch",
            Schedule = new AlarmSchedule
            {
                Kind = AlarmSchedule.IntervalKind,
                EveryMinutes = 180,
                Anchor = justSet,
            },
        };

        Check("choosing an interval does not ring the alarm on the spot",
            AlarmScheduler.Classify(interval, justSet, justSet, TimeSpan.FromMinutes(10))
                == AlarmDueness.NotDue);

        // Nor a moment later, which is where the tick would actually land.
        Check("nor a second later when the scheduler comes round",
            AlarmScheduler.Classify(interval, justSet, justSet.AddSeconds(1), TimeSpan.FromMinutes(10))
                == AlarmDueness.NotDue);

        // Changing the number re-anchors, and must not ring either.
        interval.Schedule.EveryMinutes = 45;
        interval.Schedule.Anchor = justSet.AddMinutes(1);
        interval.Rearm();

        Check("and changing the interval does not ring it either",
            AlarmScheduler.Classify(interval, justSet.AddMinutes(1), justSet.AddMinutes(1),
                TimeSpan.FromMinutes(10)) == AlarmDueness.NotDue);

        // But it does go off when the gap has actually passed.
        var afterGap = justSet.AddMinutes(46);
        Check("it goes off once the interval has really elapsed",
            AlarmScheduler.Classify(interval, afterGap, afterGap, TimeSpan.FromMinutes(10))
                == AlarmDueness.Due);

        // And the scheduler sleeps until then rather than spinning.
        Check("and until then the scheduler has nothing to do right now",
            AlarmScheduler.UntilNext(new AlarmData { Alarms = { interval } }, justSet.AddMinutes(1))
                == AlarmScheduler.MaxSleep);
    }

    // Three days away is three missed occurrences, and exactly one of them is
    // worth being told about. Nine copies of the same reminder is worse than
    // none, and the older eight are not news.
    var away = new AlarmData
    {
        Alarms = { daily },
        LastSeen = Local(2026, 9, 10, 8, 0),
    };
    var back = Local(2026, 9, 13, 9, 0);

    var found = AlarmScheduler.Evaluate(away, back, TimeSpan.Zero);
    Check("coming back after three days reports the alarm once, not once a day",
        found.Count == 1, $"{found.Count}");
    Check("and it is the most recent occurrence that is named",
        found[0].Due == Local(2026, 9, 13, 7, 0), $"{found[0].Due}");
    Check("filed as missed, silently", found[0].How == AlarmDueness.Missed);
}

// ---- Alarms: a schedule must not carry the fields of the kind it used to be ----
//
// Found in the wild. An alarm that had spent a moment as a daily alarm and been
// put back to a single time kept "time": "07:00:00" beside its "at", and the
// screen — reading whichever field was filled in rather than the one the kind
// uses — opened an alarm set for 8:14 in the evening showing seven in the
// morning. Both halves are fixed: nothing writes the leftovers any more, and
// nothing reads them either.
{
    var staleDir = Path.Combine(root, "alarms-stale-fields");
    Directory.CreateDirectory(staleDir);

    // Copied from the shape that was actually on disk.
    File.WriteAllText(Path.Combine(staleDir, "alarms.json"), """
    {
      "alarms": [
        {
          "id": "stale1",
          "label": "Evening thing",
          "schedule": {
            "kind": "once",
            "at": "2026-09-07T20:14:00-06:00",
            "time": "07:00:00",
            "days": [],
            "everyMinutes": 180,
            "anchor": "2026-09-07T00:05:24-06:00"
          },
          "delivery": { "sound": true, "notify": true, "banner": true }
        }
      ]
    }
    """);

    var stale = new AlarmStore(staleDir).Current.Alarms[0];

    Check("a one-off carrying a leftover time is still a one-off",
        stale.Schedule.Kind == AlarmSchedule.OnceKind && !stale.Schedule.Repeats);

    // The scheduler was never confused by this — it reads At for a once alarm —
    // and that is worth pinning, because the bug was only ever in what the
    // screen showed. An alarm going off at the right time while displaying the
    // wrong one is the more alarming version of this.
    Check("and it comes due at the time it actually says",
        AlarmOccurrence.Next(stale.Schedule, DateTimeOffset.Parse("2026-09-07T19:00:00-06:00"))
            == DateTimeOffset.Parse("2026-09-07T20:14:00-06:00"),
        $"{AlarmOccurrence.Next(stale.Schedule, DateTimeOffset.Parse("2026-09-07T19:00:00-06:00"))}");

    // The screen shows the instant in this machine's zone — 8:14 PM in the
    // zone it was found in, 2:14 AM on a UTC build machine — so the expected
    // text is worked out from "at" rather than written down. The leftover would
    // read 7:00 AM, which "at" lands on in no real zone.
    var staleExpected = DateTimeOffset.Parse("2026-09-07T20:14:00-06:00").ToLocalTime().ToString("h:mm tt");
    Check("not at the hour left behind in a field it does not use",
        AlarmSummary.TimeText(stale) == staleExpected,
        $"{AlarmSummary.TimeText(stale)}, expected {staleExpected}");

    // The other half: a repeat must not keep the one-off's instant either, or
    // the file says two different things about when the alarm goes off.
    var wasOnce = new AlarmSchedule
    {
        Kind = AlarmSchedule.DailyKind,
        TimeOfDay = new TimeSpan(21, 0, 0),
        Anchor = DateTimeOffset.Now,
        At = DateTimeOffset.Now.AddYears(-1),
    };

    Check("a daily rule ignores a stale instant when working out its next time",
        AlarmOccurrence.Next(wasOnce, DateTimeOffset.Now)?.ToLocalTime().TimeOfDay
            == new TimeSpan(21, 0, 0),
        $"{AlarmOccurrence.Next(wasOnce, DateTimeOffset.Now)}");
}

// ---- Alarms: a live ring must not erase the record of what was missed ----
//
// Reported: an alarm going off wiped the missed summary off the screen. The two
// answer different questions — "this is happening now" and "these did not happen
// while you were away" — and the arrival of one is no reason to discard the
// other. The sharp case is a repeating alarm, where the alarm that rings is the
// very same one that was missed.
{
    static DateTimeOffset Local(int y, int m, int d, int h, int min)
    {
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    var eraseDir = Path.Combine(root, "alarm-missed-erased");
    Directory.CreateDirectory(eraseDir);

    var rang = new List<(string Label, bool Late)>();
    var anchor = Local(2026, 9, 9, 8, 0);

    var seed = new AlarmStore(eraseDir);
    seed.Current.Alarms.Add(new Alarm
    {
        Label = "Stretch",
        Schedule = new AlarmSchedule
        {
            Kind = AlarmSchedule.IntervalKind,
            EveryMinutes = 45,
            Anchor = anchor,
        },
    });
    // Nothing has run since just after it was set, so the occurrences since are
    // all unheard.
    seed.Current.LastSeen = anchor.AddMinutes(1);
    seed.Save();

    AlarmService OpenErase(DateTimeOffset now)
    {
        var svc = new AlarmService(
            new AlarmStore(eraseDir), new CountingDelivery(rang), () => TimeSpan.FromMinutes(10));
        svc.Clock = () => now;
        return svc;
    }

    // Occurrences are at 8:45, 9:30, 10:15, 11:00. Coming back at 10:40 is
    // twenty-five minutes past the last of them — well outside the ten-minute
    // wake grace, so it is missed rather than merely late.
    using (var back = OpenErase(anchor.AddMinutes(160)))
    {
        back.Start();
        Check("the alarm is filed as missed", back.Data.Alarms[0].Outcome == AlarmOutcome.Missed,
            back.Data.Alarms[0].Outcome);
        Check("with a count of what went unheard",
            back.Data.Alarms[0].MissedCount == 3, $"{back.Data.Alarms[0].MissedCount}");
        Check("and it makes no noise", rang.Count == 0);
    }

    // Now the application stays running up to the next occurrence, so that one
    // is a genuine live ring rather than another catch-up. Ticking minute by
    // minute is what the scheduler really does, and it is what keeps the
    // heartbeat fresh enough to count as "something was here".
    using (var live = OpenErase(anchor.AddMinutes(160)))
    {
        live.Start();

        for (var minute = 161; minute <= 180; minute++)
            live.Tick(anchor.AddMinutes(minute));

        Check("the same alarm then goes off for its next occurrence", rang.Count == 1,
            $"{rang.Count}");

        var alarm = live.Data.Alarms[0];

        Check("its latest outcome is that it rang", alarm.Outcome == AlarmOutcome.Rang,
            alarm.Outcome);

        // The point. The three that went unheard did not un-happen because a
        // fourth one rang, and the screen must still be able to say so.
        Check("but the record of what was missed survives the ring",
            alarm.MissedAt is not null, $"{alarm.MissedAt}");
        Check("including how many there were",
            alarm.MissedCount == 3, $"{alarm.MissedCount}");
        Check("and the screen still reports it as missed",
            alarm.HasMissedReport);
    }
}

// ---- Alarms: a one-off with no date means the next time the clock reads that ----
{
    static DateTimeOffset LocalAt(int y, int m, int d, int h, int min)
    {
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    var breakfast = new TimeSpan(7, 0, 0);

    Check("seven o'clock asked for at five in the morning is this morning",
        AlarmOccurrence.NextTimeOfDay(breakfast, LocalAt(2026, 9, 9, 5, 0))
            == LocalAt(2026, 9, 9, 7, 0));

    Check("and asked for at nine it is tomorrow morning",
        AlarmOccurrence.NextTimeOfDay(breakfast, LocalAt(2026, 9, 9, 9, 0))
            == LocalAt(2026, 9, 10, 7, 0));

    // Exactly now counts as passed. Setting an alarm for the moment you are
    // setting it should not go off while your hand is still on the control.
    Check("and asked for at exactly seven it is tomorrow, not this instant",
        AlarmOccurrence.NextTimeOfDay(breakfast, LocalAt(2026, 9, 9, 7, 0))
            == LocalAt(2026, 9, 10, 7, 0));

    // A minute before counts as ahead, so the boundary is not off by a day.
    Check("a minute before seven is still this morning",
        AlarmOccurrence.NextTimeOfDay(breakfast, LocalAt(2026, 9, 9, 6, 59))
            == LocalAt(2026, 9, 9, 7, 0));

    // Resolved through the wall clock, so an alarm asked for the morning the
    // clocks change lands on that morning's seven rather than an hour off it.
    var acrossChange = Enumerable.Range(0, 400)
        .Select(d => LocalAt(2026, 1, 1, 12, 0).AddDays(d))
        .FirstOrDefault(day => TimeZoneInfo.Local.GetUtcOffset(day.LocalDateTime)
            != TimeZoneInfo.Local.GetUtcOffset(day.LocalDateTime.AddDays(1)));

    if (acrossChange != default)
    {
        var landed = AlarmOccurrence.NextTimeOfDay(breakfast, acrossChange);
        Check("and the next seven is seven even over a clock change",
            landed.ToLocalTime().TimeOfDay == breakfast, $"{landed:o}");
    }
}

// ---- Alarms: the countdown does not lose a minute to truncation ----
//
// Reported: setting an alarm for nine minutes' time and being told "In 8 min"
// reads as a minute going missing at the moment it is set. Worst on an interval,
// where the gap is counted from the instant you chose it, so the alarm then
// appears to ring late against its own countdown.
{
    static string Ahead(TimeSpan away) => AlarmSummary.StateText(new Alarm
    {
        Schedule = new AlarmSchedule { At = DateTimeOffset.Now + away },
    });

    var nine = Ahead(TimeSpan.FromMinutes(9));
    Check("nine minutes out shows the seconds rather than swallowing them",
        System.Text.RegularExpressions.Regex.IsMatch(nine, @"^In 8 min \d{1,2} s$"), nine);

    var underAMinute = Ahead(TimeSpan.FromSeconds(40));
    Check("under a minute counts in seconds instead of giving up",
        System.Text.RegularExpressions.Regex.IsMatch(underAMinute, @"^In \d{1,2} s$"), underAMinute);

    // Above an hour the seconds are noise and the line settles down to changing
    // once a minute — but they are rounded away rather than cut, or the same
    // vanishing unit appears a band higher up.
    var hours = Ahead(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(20));
    Check("above an hour it keeps to hours and minutes",
        hours == "In 3 h 20 min", hours);

    var exactly = Ahead(TimeSpan.FromHours(3));
    Check("and a round number of hours says so, without a trailing zero",
        exactly == "In 3 h", exactly);

    var days = Ahead(TimeSpan.FromDays(3));
    Check("three days out is three days, not two", days == "In 3 days", days);

    var oneDay = Ahead(TimeSpan.FromDays(1));
    Check("and the day boundary rounds up into a day rather than showing 24 h",
        oneDay == "In 1 day", oneDay);

    // The boundary that used to read "In less than a minute" for a whole minute.
    var justOver = Ahead(TimeSpan.FromSeconds(61));
    Check("just over a minute is a minute and a second, not a shrug",
        System.Text.RegularExpressions.Regex.IsMatch(justOver, @"^In 1 min \d{1,2} s$"), justOver);
}

// ---- Alarms: coming home from a holiday ----
//
// One row per alarm, but the row says how many went unheard. "Missed" after
// four days away is true and tells you nothing; the count is the whole reason
// anybody looks at the screen on getting back.
{
    static DateTimeOffset Local(int y, int m, int d, int h, int min)
    {
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    var daily7 = new AlarmSchedule
    {
        Kind = AlarmSchedule.DailyKind,
        TimeOfDay = new TimeSpan(7, 0, 0),
        Anchor = Local(2026, 9, 1, 12, 0),
    };

    // Away from the evening of the 8th, back on the afternoon of the 12th: the
    // 9th, 10th, 11th and 12th all came due unheard.
    var left = Local(2026, 9, 8, 20, 0);
    var home = Local(2026, 9, 12, 15, 0);

    Check("four mornings went by while nobody was there",
        AlarmOccurrence.CountBetween(daily7, left, home) == 4,
        $"{AlarmOccurrence.CountBetween(daily7, left, home)}");

    // The boundaries, which is where a count like this goes wrong. The window is
    // open at the start and closed at the end: an occurrence exactly at the
    // moment of leaving was heard, one exactly at the moment of return was not.
    Check("an occurrence exactly at the start of the window is not counted again",
        AlarmOccurrence.CountBetween(daily7, Local(2026, 9, 9, 7, 0), Local(2026, 9, 10, 7, 0)) == 1);
    Check("and one exactly at the end of it is",
        AlarmOccurrence.CountBetween(daily7, Local(2026, 9, 9, 8, 0), Local(2026, 9, 10, 7, 0)) == 1);
    Check("a window with nothing in it counts nothing",
        AlarmOccurrence.CountBetween(daily7, Local(2026, 9, 9, 8, 0), Local(2026, 9, 9, 9, 0)) == 0);
    Check("and a backwards window is not an error, just empty",
        AlarmOccurrence.CountBetween(daily7, home, left) == 0);

    // Now through the service, which is what actually writes the number down.
    var holidayDir = Path.Combine(root, "alarm-holiday");
    Directory.CreateDirectory(holidayDir);

    var heard = new List<(string Label, bool Late)>();

    var holidayStore = new AlarmStore(holidayDir);
    holidayStore.Current.Alarms.Add(new Alarm { Label = "Take pills", Schedule = daily7 });
    holidayStore.Current.Alarms.Add(new Alarm
    {
        Label = "Wake up",
        Schedule = new AlarmSchedule
        {
            Kind = AlarmSchedule.DailyKind,
            TimeOfDay = new TimeSpan(6, 30, 0),
            Anchor = Local(2026, 9, 1, 12, 0),
        },
    });
    holidayStore.Current.LastSeen = left;
    holidayStore.Save();

    using (var holiday = new AlarmService(
        new AlarmStore(holidayDir), new CountingDelivery(heard), () => TimeSpan.FromMinutes(10)))
    {
        holiday.Clock = () => home;
        holiday.Start();

        Check("neither alarm makes a noise days later", heard.Count == 0);

        var pills = holiday.Data.Alarms[0];
        var wake = holiday.Data.Alarms[1];

        Check("the pills alarm counted its four", pills.MissedCount == 4, $"{pills.MissedCount}");
        Check("and so did the wake-up one", wake.MissedCount == 4, $"{wake.MissedCount}");

        // The line the user actually reads.
        Check("which is what the row says",
            AlarmSummary.MissedText(pills) == "Missed 4 alarms — last was due at 7:00 AM",
            AlarmSummary.MissedText(pills));

        // One row each, not four each.
        Check("and there is still one row per alarm, not one per morning",
            holiday.Data.Alarms.Count == 2);
    }

    // A single missed occurrence keeps the wording it always had — "Missed 1
    // alarms" would be a bug you could read from across the room.
    var once = new Alarm
    {
        Schedule = new AlarmSchedule { At = Local(2026, 9, 12, 7, 0) },
        Outcome = AlarmOutcome.Missed,
        FiredAt = Local(2026, 9, 12, 7, 0),
    };
    Check("one missed occurrence does not start counting",
        AlarmSummary.MissedText(once) == "Missed — was due at 7:00 AM",
        AlarmSummary.MissedText(once));

    // Back inside the wake grace: the newest rings, the older ones are still
    // owed an explanation.
    var lateWithHistory = new Alarm
    {
        Schedule = daily7,
        Outcome = AlarmOutcome.Late,
        FiredAt = Local(2026, 9, 12, 7, 0),
        MissedCount = 3,
    };
    Check("an alarm that rings late still reports what came before it",
        AlarmSummary.StateText(lateWithHistory)
            == "Went off late — was due at 7:00 AM, and 3 before that were missed",
        AlarmSummary.StateText(lateWithHistory));
}

// ---- Alarms: a first run has no heartbeat to compare against ----
{
    // Null LastSeen must not read as "the machine has been asleep since the
    // epoch", which would silently miss the very first alarm anyone sets.
    var fresh = new AlarmData
    {
        LastSeen = null,
        Alarms = { new Alarm { Schedule = new AlarmSchedule { At = When(2026, 9, 6, 7, 0) } } },
    };

    var found = AlarmScheduler.Evaluate(fresh, When(2026, 9, 6, 7, 0), TimeSpan.FromMinutes(10));
    Check("with no heartbeat yet, an alarm due now still rings",
        found.Count == 1 && found[0].How == AlarmDueness.Due,
        found.Count == 0 ? "nothing" : found[0].How.ToString());
}

// ---- Alarms: the clocks going forward ----
{
    // An alarm stored with an offset means a specific instant, and must fire at
    // that instant exactly once whatever the local calendar does around it.
    var beforeShift = new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.FromHours(0));
    var dst = new AlarmData
    {
        LastSeen = beforeShift.AddSeconds(-30),
        Alarms = { new Alarm { Schedule = new AlarmSchedule { At = beforeShift } } },
    };

    var wake = TimeSpan.FromMinutes(10);
    var hit = AlarmScheduler.Evaluate(dst, beforeShift, wake);
    Check("an alarm across a clock change fires", hit.Count == 1 && hit[0].How == AlarmDueness.Due);

    hit[0].Alarm.Outcome = AlarmOutcome.Rang;
    dst.LastSeen = beforeShift;

    // The same instant written with a different offset is the same instant.
    var sameMomentElsewhere = beforeShift.ToOffset(TimeSpan.FromHours(1));
    Check("and the same instant in another offset is the same instant",
        sameMomentElsewhere == beforeShift);
    Check("and it does not fire a second time after the shift",
        AlarmScheduler.Evaluate(dst, beforeShift.AddHours(2), wake).Count == 0);
}

// ---- Alarms: the service, across a simulated close and relaunch ----
{
    var svcDir = Path.Combine(root, "alarm-service");
    Directory.CreateDirectory(svcDir);

    var wakeGrace = TimeSpan.FromMinutes(10);
    var due = When(2026, 9, 6, 7, 0);

    // Counts what would actually have reached the user. Asserting on the
    // classification alone would pass even if the service dropped a ringing
    // alarm on the floor on its way out.
    var delivered = new List<(string Label, bool Late)>();

    AlarmService Open(DateTimeOffset now)
    {
        var svc = new AlarmService(new AlarmStore(svcDir), new CountingDelivery(delivered), () => wakeGrace);
        svc.Clock = () => now;
        return svc;
    }

    // Set the alarm, the evening before.
    {
        using var evening = Open(When(2026, 9, 5, 22, 0));
        evening.Data.Alarms.Add(new Alarm { Label = "Wake", Schedule = new AlarmSchedule { At = due } });
        Check("the alarm is saved when it is set", evening.Save());
        evening.Tick(When(2026, 9, 5, 22, 0));
        Check("nothing goes off the evening before", delivered.Count == 0);
    }

    // Same file, hours later, nothing having run in between: the relaunch. Two
    // minutes overdue is inside the wake grace, so it should still make a noise
    // and say which time it means.
    {
        using var morning = Open(due.AddMinutes(2));
        morning.Start();

        Check("a recently-due alarm rings on relaunch", delivered.Count == 1,
            $"{delivered.Count} delivered");
        Check("and says it is announcing a time that has passed",
            delivered.Count == 1 && delivered[0].Late);
        Check("it is recorded as late", morning.Data.Alarms[0].Outcome == AlarmOutcome.Late,
            morning.Data.Alarms[0].Outcome);
        Check("reporting the time it was meant to be, not when it was found",
            morning.Data.Alarms[0].FiredAt == due, $"{morning.Data.Alarms[0].FiredAt}");
    }

    // And it stays spent across yet another launch.
    {
        delivered.Clear();
        using var later = Open(due.AddHours(1));
        later.Start();
        Check("it does not ring again on the next launch", delivered.Count == 0);

        // The switch went off with it. Spent already stopped it firing, but
        // nothing said so on the row — and an alarm with no date shows the time
        // and nothing else, so a 7:00 one-off that had rung was indistinguishable
        // from a daily 7:00 waiting for tomorrow.
        Check("a one-off switches itself off once it has gone off",
            !later.Data.Alarms[0].IsEnabled);

        // Turning it back on is asking for it again — and it lands in the
        // future. Re-arming an alarm whose time is an hour behind us would put
        // an overdue alarm back in the list, and the very next tick would ring
        // it: the switch would make a noise instead of setting an alarm.
        var again = later.Data.Alarms[0];
        again.Rearm();
        AlarmOccurrence.RollForward(again.Schedule, due.AddHours(1));

        Check("switching it back on moves it ahead of the clock rather than ringing",
            again.Schedule.At == When(2026, 9, 7, 7, 0), $"{again.Schedule.At}");
    }

    // A day was asked for, so a day is what it keeps. Rolling this one would be
    // answering a different question — the point of picking the date is that it
    // is that date and no other.
    {
        var dated = new AlarmSchedule { At = When(2026, 9, 6, 7, 0), OnDate = true };

        Check("a one-off set for a particular day is not moved off it",
            !AlarmOccurrence.RollForward(dated, When(2026, 9, 6, 9, 0))
            && dated.At == When(2026, 9, 6, 7, 0), $"{dated.At}");
    }

    // Nothing to roll: it has not happened yet.
    {
        var ahead = new AlarmSchedule { At = When(2026, 9, 6, 7, 0) };

        Check("and one still ahead of the clock is left exactly where it is",
            !AlarmOccurrence.RollForward(ahead, When(2026, 9, 6, 6, 0))
            && ahead.At == When(2026, 9, 6, 7, 0), $"{ahead.At}");
    }

    // ---- A dated one-off whose day has gone cannot be armed ----
    //
    // The other side of RollForward declining to move a dated alarm. Arming one
    // anyway is what the switch used to do, and the result was worse than a
    // wrong noise: the next tick classified it — silently, being long past the
    // wake grace — as missed, which switched it off again. The switch appeared
    // to do nothing at all.
    {
        var gone = new AlarmSchedule { At = When(2026, 9, 6, 7, 0), OnDate = true };

        Check("a day that has gone is refused rather than armed",
            AlarmOccurrence.DayHasPassed(gone, When(2026, 9, 13, 7, 0)));

        Check("the day itself is still fair game right up to the moment",
            !AlarmOccurrence.DayHasPassed(gone, When(2026, 9, 6, 6, 59)));

        // A dateless one is never refused — it has somewhere to go, and
        // RollForward takes it there.
        var dateless = new AlarmSchedule { At = When(2026, 9, 6, 7, 0), OnDate = false };

        Check("while one with no day chosen is never refused, having a next time",
            !AlarmOccurrence.DayHasPassed(dateless, When(2026, 9, 13, 7, 0)));

        // Nor is a repeat, whose rule always has a next occurrence.
        var daily = new AlarmSchedule
        {
            Kind = AlarmSchedule.DailyKind,
            TimeOfDay = new TimeSpan(7, 0, 0),
            Anchor = When(2026, 9, 1, 0, 0),
        };

        Check("and neither is a repeat, which is never out of days",
            !AlarmOccurrence.DayHasPassed(daily, When(2026, 9, 13, 7, 0)));
    }

    // ---- A repeating alarm, all the way through the service ----
    //
    // Classification is tested on its own above; this is the wiring. The service
    // is what writes FiredAt, and for a repeat that field is not a record for
    // the user, it is the only thing standing between a daily alarm and ringing
    // on every tick from seven o'clock onwards.
    {
        var dailyDir = Path.Combine(root, "alarm-service-daily");
        Directory.CreateDirectory(dailyDir);

        var rang = new List<(string Label, bool Late)>();

        AlarmService OpenDaily(DateTimeOffset now)
        {
            var svc = new AlarmService(
                new AlarmStore(dailyDir), new CountingDelivery(rang), () => wakeGrace);
            svc.Clock = () => now;
            return svc;
        }

        static DateTimeOffset LocalAt(int y, int m, int d, int h, int min)
        {
            var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        }

        var setAt = LocalAt(2026, 9, 5, 22, 0);

        using (var evening = OpenDaily(setAt))
        {
            evening.Data.Alarms.Add(new Alarm
            {
                Label = "Pills",
                Schedule = new AlarmSchedule
                {
                    Kind = AlarmSchedule.DailyKind,
                    TimeOfDay = new TimeSpan(7, 0, 0),
                    Anchor = setAt,
                },
            });
            evening.Save();
            evening.Tick(setAt);
            Check("a daily alarm does not go off the evening it is set", rang.Count == 0);
        }

        using (var morning = OpenDaily(LocalAt(2026, 9, 6, 7, 0)))
        {
            morning.Tick(LocalAt(2026, 9, 6, 7, 0));
            Check("it goes off at seven", rang.Count == 1, $"{rang.Count}");

            // The guard. Ninety ticks through the morning, one ring.
            for (var minute = 1; minute <= 90; minute++)
                morning.Tick(LocalAt(2026, 9, 6, 7, 0).AddMinutes(minute));

            Check("and once only, however many times the scheduler comes round",
                rang.Count == 1, $"{rang.Count} rings by half past eight");

            Check("the occurrence it handled is what was written down",
                morning.Data.Alarms[0].FiredAt == LocalAt(2026, 9, 6, 7, 0),
                $"{morning.Data.Alarms[0].FiredAt}");

            // A one-off switches itself off on ringing, having had its moment.
            // A repeat has not: it is due again tomorrow, and turning it off
            // would be the alarm cancelling itself.
            Check("a repeating alarm stays armed after it rings",
                morning.Data.Alarms[0].IsEnabled);
        }

        // The next day, from a fresh service reading the same file — which is
        // the case that matters, since nothing is held in memory between them.
        using (var tomorrow = OpenDaily(LocalAt(2026, 9, 7, 7, 0)))
        {
            tomorrow.Start();
            Check("it goes off again the next morning", rang.Count == 2, $"{rang.Count}");
            Check("and the schedule on disk was never rewritten to say so",
                tomorrow.Data.Alarms[0].Schedule.At is null
                && tomorrow.Data.Alarms[0].Schedule.TimeOfDay == new TimeSpan(7, 0, 0),
                $"{tomorrow.Data.Alarms[0].Schedule.At}");
        }
    }

    // The silent case, on its own file: hours overdue with nothing running.
    {
        var missedDir = Path.Combine(root, "alarm-service-missed");
        Directory.CreateDirectory(missedDir);
        var missedDelivery = new List<(string, bool)>();

        var seeded = new AlarmStore(missedDir);
        seeded.Current.Alarms.Add(new Alarm { Label = "Long gone", Schedule = new AlarmSchedule { At = due } });
        seeded.Current.LastSeen = due.AddHours(-6);
        seeded.Save();

        using var svc = new AlarmService(
            new AlarmStore(missedDir), new CountingDelivery(missedDelivery), () => wakeGrace);
        svc.Clock = () => due.AddHours(3);
        svc.Start();

        Check("an alarm missed by hours makes no sound at all", missedDelivery.Count == 0);
        Check("but it is recorded as missed so the screen can list it",
            svc.Data.Alarms[0].Outcome == AlarmOutcome.Missed, svc.Data.Alarms[0].Outcome);
        Check("and it reports the time it was due", svc.Data.Alarms[0].FiredAt == due);

        // Missed is a moment gone, exactly as much as rung is. A one-off that
        // nobody heard must not sit there switched on waiting for the next time
        // the clock reads that time — that would turn the alarm you slept
        // through into a daily one, which is the whole thing being fixed.
        Check("a missed one-off is switched off too, not left waiting for the next 7:00",
            !svc.Data.Alarms[0].IsEnabled);

        // And it still says so. The switch going off must not take the report
        // with it: this is the alarm most worth reading about.
        Check("while still being listed among the missed",
            svc.Data.Alarms[0].HasMissedReport);
        Check("saying what happened rather than merely that it is off",
            AlarmSummary.SummaryText(svc.Data.Alarms[0]).Contains("Missed"),
            AlarmSummary.SummaryText(svc.Data.Alarms[0]));
        Check("and naming itself in the roll call",
            AlarmSummary.MissedLine(svc.Data.Alarms[0]).StartsWith("Long gone", StringComparison.Ordinal),
            AlarmSummary.MissedLine(svc.Data.Alarms[0]));
    }

    // The heartbeat has to reach the disk, or every gap looks like a sleep.
    {
        var beatDir = Path.Combine(root, "alarm-service-heartbeat");
        Directory.CreateDirectory(beatDir);

        using (var svc = new AlarmService(
                   new AlarmStore(beatDir), new CountingDelivery(new List<(string, bool)>()), () => wakeGrace))
        {
            svc.Clock = () => due;
            svc.Flush();
        }

        Check("the heartbeat is written on the way out",
            new AlarmStore(beatDir).Current.LastSeen == due,
            $"{new AlarmStore(beatDir).Current.LastSeen}");
    }
}

// ---- Alarms: choosing something that can actually play the file ----
{
    var all = new[] { "paplay", "pw-play", "aplay", "ffplay" };

    Check("a wav prefers the sound server over raw ALSA",
        SoundService.ChoosePlayer("x.wav", all) == "paplay");
    Check("an ogg goes to the sound server too",
        SoundService.ChoosePlayer("x.ogg", all) == "paplay");
    Check("pw-play stands in when paplay is absent",
        SoundService.ChoosePlayer("x.oga", new[] { "pw-play", "aplay" }) == "pw-play");

    // The one that matters. aplay handed an ogg produces noise or nothing and
    // exits happily, so an alarm would fail in the one way nobody notices:
    // silently, at the moment it was needed.
    Check("an ogg is never handed to aplay, which cannot play it",
        SoundService.ChoosePlayer("x.ogg", new[] { "aplay" }) is null,
        SoundService.ChoosePlayer("x.ogg", new[] { "aplay" }));
    Check("nor is a flac", SoundService.ChoosePlayer("x.flac", new[] { "aplay" }) is null);

    // Only ffplay decodes mp3; paplay being present is not an answer.
    Check("an mp3 needs ffplay specifically",
        SoundService.ChoosePlayer("x.mp3", new[] { "paplay", "pw-play", "aplay" }) is null);
    Check("and finds it when it is there",
        SoundService.ChoosePlayer("x.mp3", all) == "ffplay");

    Check("aplay is still right for a wav when it is all there is",
        SoundService.ChoosePlayer("x.wav", new[] { "aplay" }) == "aplay");

    Check("an unknown extension plays on nothing",
        SoundService.ChoosePlayer("x.txt", all) is null);
    Check("a file with no extension plays on nothing",
        SoundService.ChoosePlayer("noises", all) is null);
    Check("nothing installed means nothing chosen",
        SoundService.ChoosePlayer("x.wav", Array.Empty<string>()) is null);

    // Case is the filesystem's business, not ours.
    Check("extensions are matched case-insensitively",
        SoundService.ChoosePlayer("X.WAV", all) == "paplay");

    // Refusing to play is reported, never silent — the whole point.
    var gone = new AlarmDelivery { SoundFile = Path.Combine(root, "no-such-sound.ogg") };
    Check("a sound file that has gone missing is reported",
        SoundService.Play(gone) is not null, SoundService.Play(gone));
}

// ---- Alarms: a length in fractions, and in milliseconds ----
{
    var typed = new AlarmDelivery
    {
        Repeat = AlarmRepeat.Duration,
        RepeatMs = 1530,
        RepeatSeconds = 2,
        RepeatUnit = SoundRepeat.Seconds,
    };

    Check("a fractional length is the cut-off, to the millisecond",
        SoundRepeat.Limit(typed) == TimeSpan.FromMilliseconds(1530), $"{SoundRepeat.Limit(typed)}");
    Check("and reads back as it was typed",
        SoundRepeat.Describe(typed) == "Repeats for 1.53 seconds", SoundRepeat.Describe(typed));
    Check("a quarter of a second plays for a quarter of a second, not zero",
        SoundRepeat.Limit(new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatMs = 250, RepeatSeconds = 1 })
            == TimeSpan.FromMilliseconds(250));
    Check("the whole-second field older copies read is rounded, and never zero",
        SoundRepeat.WholeSeconds(1530) == 2 && SoundRepeat.WholeSeconds(1499) == 1
        && SoundRepeat.WholeSeconds(0.5) == 1,
        $"{SoundRepeat.WholeSeconds(1530)} {SoundRepeat.WholeSeconds(1499)} {SoundRepeat.WholeSeconds(0.5)}");

    // A file from before milliseconds: only whole seconds, no unit. It plays
    // exactly as long as it did, and reads in minutes where it divides.
    var old = new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatSeconds = 120 };
    Check("an old whole-second length still means what it meant",
        SoundRepeat.Limit(old) == TimeSpan.FromSeconds(120)
        && SoundRepeat.Describe(old) == "Repeats for 2 minutes", SoundRepeat.Describe(old));
    Check("and one that is not whole minutes reads in seconds",
        SoundRepeat.Describe(new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatSeconds = 90 })
            == "Repeats for 90 seconds");

    // An older copy changes the length. It writes the field it knows and
    // carries the other through untouched — now stale. The one it changed wins.
    var editedByOld = new AlarmDelivery
    {
        Repeat = AlarmRepeat.Duration,
        RepeatMs = 1530,
        RepeatSeconds = 45,
        RepeatUnit = SoundRepeat.Seconds,
    };
    Check("when an older copy has changed the seconds, they win over the stale milliseconds",
        SoundRepeat.Limit(editedByOld) == TimeSpan.FromSeconds(45), $"{SoundRepeat.Limit(editedByOld)}");
    Check("and it reads as what it now is",
        SoundRepeat.Describe(editedByOld) == "Repeats for 45 seconds", SoundRepeat.Describe(editedByOld));

    Check("still capped at an hour",
        SoundRepeat.Limit(new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatMs = 9e9, RepeatSeconds = SoundRepeat.WholeSeconds(9e9) })
            == SoundRepeat.MaxDuration);

    // On disk, an older copy must still be able to read the file at all: it
    // parses repeatSeconds as a whole number, and a fraction there would make it
    // set aside every alarm as damaged.
    var dir = Path.Combine(root, "alarms-fraction");
    Directory.CreateDirectory(dir);
    var fracStore = new AlarmStore(dir);
    fracStore.Current.Alarms.Add(new Alarm { Label = "Short", Delivery = typed });
    fracStore.Save();

    var raw = File.ReadAllText(Path.Combine(dir, "alarms.json"));
    Check("the file keeps a whole number where older copies read one",
        raw.Contains("\"repeatSeconds\": 2,") && raw.Contains("\"repeatMs\": 1530"), raw);

    using var doc = JsonDocument.Parse(raw);
    var asOld = doc.RootElement.GetProperty("alarms")[0].GetProperty("delivery").GetProperty("repeatSeconds");
    Check("and that number parses as an integer, as an older copy needs it to",
        asOld.TryGetInt32(out var whole) && whole == 2, asOld.ToString());

    var back = new AlarmStore(dir).Current.Alarms[0].Delivery;
    Check("and it comes back as it went",
        back.RepeatMs == 1530 && back.RepeatUnit == "s" && SoundRepeat.Describe(back) == "Repeats for 1.53 seconds",
        SoundRepeat.Describe(back));
}

// ---- Alarms: how long the sound keeps going ----
{
    // Repeating is decided purely, so every boundary can be asserted at the
    // exact play rather than by listening to a speaker for two minutes.

    var once = new AlarmDelivery { Repeat = AlarmRepeat.Once };
    Check("a sound that plays once does not play twice",
        !SoundRepeat.ShouldPlayAgain(once, 1, TimeSpan.Zero));
    Check("and says so in words", SoundRepeat.Describe(once) == "Plays once",
        SoundRepeat.Describe(once));

    var five = new AlarmDelivery { Repeat = AlarmRepeat.Times, RepeatTimes = 5 };
    Check("five times keeps going after the fourth",
        SoundRepeat.ShouldPlayAgain(five, 4, TimeSpan.FromMinutes(9)));
    Check("and stops after the fifth — five means five",
        !SoundRepeat.ShouldPlayAgain(five, 5, TimeSpan.Zero));
    Check("a counted repeat counts on screen",
        SoundRepeat.ProgressText(five, 2) == "Ring 2 of 5", SoundRepeat.ProgressText(five, 2));

    // A count is the only honest progress: nothing measures the file's length,
    // so the two modes with no knowable total count up instead of down.
    var until = new AlarmDelivery { Repeat = AlarmRepeat.UntilDismissed };
    Check("until dismissed never stops on its own",
        SoundRepeat.ShouldPlayAgain(until, 5000, TimeSpan.FromHours(9)));
    Check("and it needs something to stop it", SoundRepeat.NeedsStopping(until));
    Check("its counter has no total to count towards",
        SoundRepeat.ProgressText(until, 4) == "Ring 4", SoundRepeat.ProgressText(until, 4));
    Check("and the first ring is not announced at all",
        SoundRepeat.ProgressText(until, 1) is null);

    var timed = new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatSeconds = 120 };
    Check("a timed repeat keeps going inside its limit",
        SoundRepeat.ShouldPlayAgain(timed, 12, TimeSpan.FromSeconds(119)));
    Check("and starts no new ring once the limit is up",
        !SoundRepeat.ShouldPlayAgain(timed, 12, TimeSpan.FromSeconds(120)));
    Check("the limit is armed as a cut-off", SoundRepeat.Limit(timed) == TimeSpan.FromSeconds(120));
    Check("but only for the mode that has one",
        SoundRepeat.Limit(five) == TimeSpan.Zero && SoundRepeat.Limit(until) == TimeSpan.Zero);
    Check("and it reads back in the units it was typed in",
        SoundRepeat.Describe(timed) == "Repeats for 2 minutes", SoundRepeat.Describe(timed));

    var odd = new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatSeconds = 90 };
    Check("a length that is not whole minutes stays in seconds",
        SoundRepeat.Describe(odd) == "Repeats for 90 seconds", SoundRepeat.Describe(odd));

    // Every path has to leave at least one noise behind. A delivery that said
    // "sound: yes" and made none looks exactly like an alarm never set.
    var nonsense = new[]
    {
        new AlarmDelivery { Repeat = AlarmRepeat.Times, RepeatTimes = 0 },
        new AlarmDelivery { Repeat = AlarmRepeat.Times, RepeatTimes = null },
        new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatSeconds = 0 },
        new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatSeconds = null },
    };
    Check("a nonsensical repeat still rings once, never zero times",
        nonsense.All(d => !SoundRepeat.ShouldPlayAgain(d, 1, TimeSpan.Zero)));

    // Deliberately the opposite reading to an unknown schedule kind: an
    // unreadable repeat mode must not silence a perfectly legible alarm.
    var future = new AlarmDelivery { Repeat = "fibonacci", RepeatTimes = 40 };
    Check("a repeat mode from a later version rings once rather than not at all",
        !SoundRepeat.ShouldPlayAgain(future, 1, TimeSpan.Zero)
        && SoundRepeat.Describe(future) == "Plays once");

    // A hand-edited file asking for two million rings is until-dismissed
    // wearing a disguise, with nothing on screen saying so.
    var greedy = new AlarmDelivery { Repeat = AlarmRepeat.Times, RepeatTimes = 2_000_000 };
    Check("an absurd count is clamped to something the screen can state",
        SoundRepeat.Times(greedy) == SoundRepeat.MaxTimes, $"{SoundRepeat.Times(greedy)}");
    Check("and an absurd length is clamped too",
        SoundRepeat.Limit(new AlarmDelivery { Repeat = AlarmRepeat.Duration, RepeatSeconds = 999_999 })
            == SoundRepeat.MaxDuration);

    Check("three plays that ended instantly is a broken sound device, not a repeat",
        SoundRepeat.LooksLikeAFault(3) && !SoundRepeat.LooksLikeAFault(2));
}

// ---- Alarms: the repeat really does chain, and Stop really does stop it ----
//
// Everything above is the decision; this is the machinery. Repeating hangs off
// the player process exiting, and none of the pure tests can tell whether that
// wiring is connected — so this plays a real (silent) file through a real
// player and counts what happens.
{
    var soundDir = Path.Combine(root, "sound-loop");
    Directory.CreateDirectory(soundDir);
    var quiet = Path.Combine(soundDir, "quiet.wav");

    // Half a second of silence: long enough not to look like the broken-device
    // fault, short enough that three of them do not slow the harness down.
    WriteSilentWav(quiet, TimeSpan.FromMilliseconds(500));

    if (SoundService.ChoosePlayerFor(quiet) is null)
    {
        // Reported rather than skipped in silence: a harness that quietly runs
        // fewer tests on one machine than another is how a green run stops
        // meaning anything.
        Check("no audio player here, so the repeat wiring goes untested", true,
            "install paplay, pw-play, aplay or ffplay to cover it");
    }
    else
    {
        var starts = 0;
        var ended = new ManualResetEventSlim(false);

        void CountStart(int n) => Interlocked.Increment(ref starts);
        void NoteEnd() => ended.Set();

        SoundService.PlayStarted += CountStart;
        SoundService.PlayEnded += NoteEnd;

        try
        {
            // Three times means three plays, and then silence on its own.
            var thrice = new AlarmDelivery { SoundFile = quiet, Repeat = AlarmRepeat.Times, RepeatTimes = 3 };

            Check("a repeating sound starts without complaint", SoundService.Play(thrice) is null);
            Check("and it stops by itself once it has had its three",
                ended.Wait(TimeSpan.FromSeconds(15)));
            Check("having played exactly three times", starts == 3, $"{starts}");
            Check("and nothing is left playing", !SoundService.IsPlaying);

            // The subtle one. Killing a player makes it exit, and an exit is
            // exactly the signal that starts the next repeat — so a Dismiss that
            // did not invalidate the run would be answered by another ring.
            starts = 0;
            ended.Reset();

            var forever = new AlarmDelivery
            {
                SoundFile = quiet,
                Repeat = AlarmRepeat.UntilDismissed,
            };

            Check("an unbounded sound starts", SoundService.Play(forever) is null);

            // Long enough to be well into the second or third ring.
            Thread.Sleep(TimeSpan.FromMilliseconds(1400));
            Check("and it is still going when nothing has stopped it", SoundService.IsPlaying);

            var beforeStop = starts;
            SoundService.Stop();

            Check("stopping it is announced", ended.Wait(TimeSpan.FromSeconds(5)));

            // The whole point: no ring may begin after the stop.
            Thread.Sleep(TimeSpan.FromMilliseconds(1200));
            Check("and no further ring begins after it — the kill is not mistaken for an ending",
                starts == beforeStop, $"{beforeStop} then {starts}");
            Check("nothing is playing afterwards", !SoundService.IsPlaying);

            // A second alarm going off while the first is still ringing replaces
            // it. This is the case the run token exists for, and the one place
            // its absence shows: the outgoing player is killed, its exit arrives
            // *after* the new run has been set up, and a handler that only asked
            // "is there a repeat rule?" would find the new one and answer by
            // starting another ring of the old sound. Two alarms, one dismissed,
            // both still audible.
            var other = Path.Combine(soundDir, "other.wav");
            WriteSilentWav(other, TimeSpan.FromMilliseconds(500));

            starts = 0;
            ended.Reset();

            SoundService.Play(new AlarmDelivery
            {
                SoundFile = quiet,
                Repeat = AlarmRepeat.UntilDismissed,
            });

            Thread.Sleep(TimeSpan.FromMilliseconds(700));

            // Counted from here, so the assertion is about the replacement's own
            // rings and not about how many the displaced sound got through.
            var beforeReplace = starts;
            ended.Reset();

            // Replaces it, with no Stop in between — the way a second alarm
            // going off does it.
            SoundService.Play(new AlarmDelivery
            {
                SoundFile = other,
                Repeat = AlarmRepeat.Times,
                RepeatTimes = 2,
            });

            // Replacing a sound is not the room going quiet. The alarm screen
            // drops its ring counter on that signal and re-subscribes on nothing,
            // so previewing twice in a row would show no count the second time.
            Check("taking over from a sound is not announced as one finishing",
                !ended.IsSet);

            Check("the replacement runs to its own end", ended.Wait(TimeSpan.FromSeconds(15)));
            Check("and nothing is left playing underneath it", !SoundService.IsPlaying);

            // Exactly two: a third would be the displaced sound answering its
            // own kill, which is what the run token is there to prevent.
            Check("having rung the number of times it asked for, and no more",
                starts - beforeReplace == 2, $"{starts - beforeReplace}");
        }
        finally
        {
            SoundService.PlayStarted -= CountStart;
            SoundService.PlayEnded -= NoteEnd;
            SoundService.Stop();
        }
    }
}

// ---- Alarms: waking the audio output before the sound ----
//
// The output is suspended when idle, and resuming it eats the start of the
// sound. A silent stream wakes it first. What can be checked without ears: the
// order things happen in, how long they wait, and that nothing is left running.
{
    var warmDir = Path.Combine(root, "sound-warm");
    Directory.CreateDirectory(warmDir);
    var quiet = Path.Combine(warmDir, "quiet.wav");
    WriteSilentWav(quiet, TimeSpan.FromMilliseconds(400));

    if (!SoundService.AvailablePlayers.Any(p => p is "paplay" or "pw-play"))
    {
        Check("no sound-server player here, so the warm-up goes untested", true,
            "install paplay or pw-play to cover it");
    }
    else
    {
        var startedAt = new List<DateTimeOffset>();
        var ended = new ManualResetEventSlim(false);
        void Started(int n) { lock (startedAt) startedAt.Add(DateTimeOffset.Now); }
        void Ended() => ended.Set();

        SoundService.PlayStarted += Started;
        SoundService.PlayEnded += Ended;

        try
        {
            SoundService.Stop();
            Check("precondition: the output is not being held awake", !SoundService.IsKeptAwake);

            // ---- Cold: wait for the output, then play ----
            var asked = DateTimeOffset.Now;
            Check("a cold sound starts without complaint",
                SoundService.Play(new AlarmDelivery { SoundFile = quiet }) is null);
            Check("and waits for the output to wake rather than playing at once",
                SoundService.IsWarming && SoundService.IsKeptAwake && startedAt.Count == 0,
                $"{SoundService.IsWarming} {SoundService.IsKeptAwake} {startedAt.Count}");
            Check("while it waits, it counts as playing, so it can be stopped",
                SoundService.IsPlaying);

            Check("it plays once the output is awake", ended.Wait(TimeSpan.FromSeconds(10)));
            var delay = startedAt.Count == 1 ? startedAt[0] - asked : TimeSpan.Zero;
            Check("about a second after it was asked for",
                delay >= TimeSpan.FromMilliseconds(900) && delay < TimeSpan.FromMilliseconds(2000),
                $"{delay.TotalMilliseconds:0} ms");
            Check("and the silent stream goes when the sound does", !SoundService.IsKeptAwake);

            // ---- Primed: the scheduler woke it a second early ----
            startedAt.Clear();
            ended.Reset();
            SoundService.Prime();
            Thread.Sleep(SoundService.WarmUp + TimeSpan.FromMilliseconds(150));
            Check("priming holds the output awake", SoundService.IsKeptAwake);

            SoundService.Play(new AlarmDelivery { SoundFile = quiet });
            Check("a primed sound starts at once, with no wait",
                startedAt.Count == 1 && !SoundService.IsWarming, $"{startedAt.Count}");
            ended.Wait(TimeSpan.FromSeconds(10));

            // ---- A length shorter than the warm-up ----
            //
            // The limit counts from the real sound, not from the warm-up. Counted
            // from Play, a quarter-second limit would expire during the wait and
            // the sound would never start at all.
            startedAt.Clear();
            ended.Reset();
            SoundService.Play(new AlarmDelivery
            {
                SoundFile = quiet,
                Repeat = AlarmRepeat.Duration,
                RepeatMs = 250,
                RepeatSeconds = 1,
            });
            Check("a quarter-second limit still ends", ended.Wait(TimeSpan.FromSeconds(10)));
            Check("having actually played, rather than expiring during the warm-up",
                startedAt.Count == 1, $"{startedAt.Count}");

            // ---- A timed repeat measures from the real sound ----
            //
            // The repeat decision measures elapsed time too, separately from the
            // cut-off timer. Counting the warm-up there would make a 1.2 s run of
            // a 0.4 s file stop after its first ring instead of its third.
            startedAt.Clear();
            ended.Reset();
            SoundService.Play(new AlarmDelivery
            {
                SoundFile = quiet,
                Repeat = AlarmRepeat.Duration,
                RepeatMs = 1200,
                RepeatSeconds = 1,
            });
            Check("a timed repeat ends", ended.Wait(TimeSpan.FromSeconds(10)));
            Check("having rung more than once in its 1.2 s — the warm-up was not counted against it",
                startedAt.Count >= 2, $"{startedAt.Count}");

            // ---- Stopped during the warm-up ----
            startedAt.Clear();
            ended.Reset();
            SoundService.Play(new AlarmDelivery { SoundFile = quiet });
            Thread.Sleep(300);
            SoundService.Stop();
            Check("stopping during the warm-up is announced", ended.Wait(TimeSpan.FromSeconds(5)));
            Thread.Sleep(SoundService.WarmUp);
            Check("and the sound never starts", startedAt.Count == 0, $"{startedAt.Count}");
            Check("nor is the output left held awake", !SoundService.IsKeptAwake && !SoundService.IsPlaying);

            // ---- Primed for an alarm that never came ----
            SoundService.Prime();
            Check("primed", SoundService.IsKeptAwake);
            Thread.Sleep(TimeSpan.FromSeconds(5.6));
            Check("a warm-up with nothing after it lets the output go after a few seconds",
                !SoundService.IsKeptAwake);
        }
        finally
        {
            SoundService.PlayStarted -= Started;
            SoundService.PlayEnded -= Ended;
            SoundService.Stop();
        }
    }

    // ---- The scheduler wakes the output a second before a sound is due ----
    {
        var primeDir = Path.Combine(root, "alarm-prime");
        Directory.CreateDirectory(primeDir);
        var primes = 0;
        var due = When(2026, 9, 6, 7, 0);

        var primeStore = new AlarmStore(primeDir);
        primeStore.Current.Alarms.Add(new Alarm { Label = "Loud", Schedule = new AlarmSchedule { At = due } });
        primeStore.Current.Alarms.Add(new Alarm { Label = "Quiet", Schedule = new AlarmSchedule { At = due.AddMinutes(-30) },
            Delivery = new AlarmDelivery { PlaySound = false } });
        primeStore.Save();

        using var svc = new AlarmService(new AlarmStore(primeDir), new CountingDelivery(new()),
            () => TimeSpan.FromMinutes(10), () => primes++);

        // In the order the clock would go. Ticked backwards, the silent alarm had
        // already gone off and switched itself off, and this check passed with
        // the filter it exists for removed.
        svc.Tick(due.AddMinutes(-30).AddMilliseconds(-500));
        Check("precondition: the silent alarm is half a second away and still on",
            svc.Data.Alarms[1].IsEnabled && !svc.Data.Alarms[1].IsSpent);
        Check("an alarm with no sound does not wake the output", primes == 0, $"{primes}");

        svc.Tick(due.AddSeconds(-3));
        Check("three seconds out, the output is left alone", primes == 0, $"{primes}");

        svc.Tick(due.AddMilliseconds(-500));
        Check("inside the last second, it is woken", primes == 1, $"{primes}");
    }
}

// ---- Alarms: snooze ----
{
    var dir = Path.Combine(root, "alarms-snooze");
    Directory.CreateDirectory(dir);
    var delivered = new List<(string Label, bool Late)>();
    var grace = TimeSpan.FromMinutes(10);
    // Local: a daily alarm's 07:00 is wall-clock time, not UTC.
    var seven = new DateTimeOffset(new DateTime(2026, 9, 6, 7, 0, 0),
        TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 9, 6, 7, 0, 0)));

    Check("an alarm with no snooze set snoozes for ten minutes",
        new Alarm().SnoozeLength == TimeSpan.FromMinutes(10));
    Check("a set length is used, fractions and all",
        new Alarm { SnoozeMs = 7.5 * 60_000 }.SnoozeLength == TimeSpan.FromMinutes(7.5));
    Check("and a hand-edited absurd one is clamped",
        new Alarm { SnoozeMs = 1e12 }.SnoozeLength == Alarm.LongestSnooze
        && new Alarm { SnoozeMs = 1 }.SnoozeLength == Alarm.ShortestSnooze);

    var snoozeStore = new AlarmStore(dir);
    var daily = new Alarm
    {
        Label = "Wake",
        Schedule = new AlarmSchedule { Kind = AlarmSchedule.DailyKind, TimeOfDay = new TimeSpan(7, 0, 0),
            Anchor = seven.AddDays(-1) },
        Delivery = new AlarmDelivery { PlaySound = false, Notify = false },
    };
    var once = new Alarm
    {
        Label = "Pills",
        Schedule = new AlarmSchedule { At = seven },
        Delivery = new AlarmDelivery { PlaySound = false, Notify = false },
    };
    snoozeStore.Current.Alarms.Add(daily);
    snoozeStore.Current.Alarms.Add(once);
    snoozeStore.Current.LastSeen = seven.AddSeconds(-30);
    snoozeStore.Save();

    using (var svc = new AlarmService(new AlarmStore(dir), new CountingDelivery(delivered), () => grace))
    {
        svc.Tick(seven);
        Check("precondition: both ring at seven", delivered.Count == 2, $"{delivered.Count}");

        var d = svc.Data.Alarms[0];
        var o = svc.Data.Alarms[1];
        var firedBefore = d.FiredAt;

        // What the shell does on Snooze, minus the window.
        d.SnoozedUntil = seven.AddMinutes(10);
        o.SnoozedUntil = seven.AddMinutes(5);
        svc.Save();

        Check("the one-off has switched itself off, as it does on ringing",
            !o.IsEnabled);
        // Asked half a minute before the sooner one: the scheduler never sleeps
        // past a minute, so this is the range where the snooze decides it.
        Check("the timer waits for the sooner snooze, not tomorrow's seven",
            AlarmScheduler.UntilNext(svc.Data, seven.AddSeconds(270)) == TimeSpan.FromSeconds(30),
            $"{AlarmScheduler.UntilNext(svc.Data, seven.AddSeconds(270))}");

        delivered.Clear();
        for (var s = 30; s < 5 * 60; s += 30) svc.Tick(seven.AddSeconds(s));
        Check("nothing rings before the snooze is up", delivered.Count == 0, $"{delivered.Count}");

        svc.Tick(seven.AddMinutes(5));
        Check("the switched-off one-off rings again when its snooze is up",
            delivered.Count == 1 && delivered[0].Label == "Pills", string.Join(",", delivered.Select(x => x.Label)));
        Check("and the snooze is spent", o.SnoozedUntil is null);

        svc.Tick(seven.AddMinutes(5).AddSeconds(30));
        Check("once", delivered.Count == 1, $"{delivered.Count}");

        svc.Tick(seven.AddMinutes(10));
        Check("the daily one rings again at its snooze",
            delivered.Count == 2 && delivered[1].Label == "Wake", string.Join(",", delivered.Select(x => x.Label)));

        // The snooze is an extra ring, not a move of the rule. Tomorrow is
        // unaffected, and the occurrence last handled is still this morning's.
        Check("without touching which occurrence was handled", d.FiredAt == firedBefore, $"{d.FiredAt}");
        Check("so tomorrow's seven is still the next",
            AlarmOccurrence.Next(d.Schedule, seven.AddMinutes(10)) == seven.AddDays(1));
        Check("and the alarm is asking for attention again", !d.Acknowledged);
    }

    // ---- A snooze across a close ----
    snoozeStore = new AlarmStore(dir);
    snoozeStore.Current.Alarms[1].SnoozedUntil = seven.AddHours(1);
    snoozeStore.Current.Alarms[0].SnoozedUntil = seven.AddHours(1).AddMinutes(5);
    snoozeStore.Current.LastSeen = seven.AddMinutes(30);
    snoozeStore.Current.Alarms[1].ClearMissedReport();
    snoozeStore.Save();

    delivered.Clear();
    using (var svc = new AlarmService(new AlarmStore(dir), new CountingDelivery(delivered), () => grace))
    {
        // Back three minutes after the first, two before the second.
        svc.Tick(seven.AddHours(1).AddMinutes(3));
        Check("a snooze that came due while closed rings late inside the wake grace",
            delivered.Count == 1 && delivered[0].Label == "Pills", string.Join(",", delivered.Select(x => x.Label)));
        Check("and the other is still waiting", svc.Data.Alarms[0].SnoozedUntil is not null);
    }

    snoozeStore = new AlarmStore(dir);
    snoozeStore.Current.Alarms[0].SnoozedUntil = seven.AddHours(2);
    snoozeStore.Current.LastSeen = seven.AddHours(1).AddMinutes(30);
    snoozeStore.Save();

    delivered.Clear();
    using (var svc = new AlarmService(new AlarmStore(dir), new CountingDelivery(delivered), () => grace))
    {
        svc.Tick(seven.AddHours(5));
        var w = svc.Data.Alarms[0];
        Check("a snooze long past is not rung", delivered.Count == 0, $"{delivered.Count}");
        Check("but reported missed, at the time it was due",
            w.SnoozedUntil is null && w.MissedAt == seven.AddHours(2), $"{w.MissedAt}");
    }

    // Giving the alarm a new time calls off a snooze from the old one.
    var edited = new Alarm { SnoozedUntil = seven };
    edited.Rearm();
    Check("re-arming calls off a snooze", edited.SnoozedUntil is null);

    // The output is woken for a snooze with a sound, like for an alarm.
    var primeDir = Path.Combine(root, "alarms-snooze-prime");
    Directory.CreateDirectory(primeDir);
    var primeStore = new AlarmStore(primeDir);
    primeStore.Current.Alarms.Add(new Alarm
    {
        Schedule = new AlarmSchedule { At = seven }, IsEnabled = false, Outcome = AlarmOutcome.Rang,
        SnoozedUntil = seven.AddMinutes(10),
    });
    primeStore.Save();
    var primes = 0;
    using (var svc = new AlarmService(new AlarmStore(primeDir), new CountingDelivery(new()), () => grace, () => primes++))
    {
        svc.Tick(seven.AddMinutes(10).AddMilliseconds(-500));
        Check("a snooze with a sound wakes the output a moment before", primes == 1, $"{primes}");
    }

    // On disk.
    var raw = File.ReadAllText(Path.Combine(primeDir, "alarms.json"));
    Check("the snooze is written down, so it survives a restart",
        raw.Contains("\"snoozedUntil\": \"2026-09-06T07:10:00"), raw);
}

// ---- Alarms: a label is text, never options ----
{
    // The label is whatever the user typed. Anything that treats it as part of
    // a command line lets a label decide how notify-send behaves.
    var hostile = "-u critical; rm -rf ~";
    var notifyArgs = NotifyService.BuildArguments(hostile, "was due at 07:00", null);

    Check("the label arrives whole, as one argument",
        notifyArgs.Count(a => a == hostile) == 1, string.Join(" | ", notifyArgs));
    Check("it is not split on its spaces",
        !notifyArgs.Any(a => a == "rm" || a == "-rf" || a == "~"), string.Join(" | ", notifyArgs));

    // Everything after the terminator is positional whatever it starts with.
    var end = notifyArgs.ToList().IndexOf("--");
    Check("the options are terminated before the user's text begins", end >= 0);
    Check("and the label comes after the terminator",
        end >= 0 && notifyArgs.Skip(end + 1).Contains(hostile));
    Check("nothing after the terminator is read as an option by us",
        end >= 0 && notifyArgs.Skip(end + 1).Count() == 2);

    // A body is user-shaped too — an alarm label can end up in either.
    var flagBody = NotifyService.BuildArguments("Wake", "--expire-time=0", null);
    Check("a body that looks like a flag is still just a body",
        flagBody.Skip(flagBody.ToList().IndexOf("--") + 1).Contains("--expire-time=0"));

    // The icon is optional, and its absence must not shift the layout.
    var withIcon = NotifyService.BuildArguments("Wake", "now", "/tmp/icon.png");
    Check("an icon is passed as its own argument",
        withIcon.ToList().IndexOf("/tmp/icon.png") == withIcon.ToList().IndexOf("-i") + 1);
    Check("and leaving it out simply omits the flag", !notifyArgs.Contains("-i"));

    Check("the alarm is marked urgent enough to stay on screen",
        notifyArgs.ToList().IndexOf("critical") == notifyArgs.ToList().IndexOf("-u") + 1);
}

// ---- Single instance ----
{
    // A fresh install directory per run, so a Daybook the user has open (or
    // an earlier run of this suite) can never be the one that answers.
    var install = Path.Combine(root, "single-instance-install");
    Directory.CreateDirectory(install);

    var first = SingleInstance.Acquire(install);
    Check("the first launch becomes the running instance", first is not null);

    var activations = 0;
    first!.Listen(() => Interlocked.Increment(ref activations));

    var second = SingleInstance.Acquire(install);
    Check("a second launch of the same install does not start", second is null);
    Check("and asks the running one to show itself", Volatile.Read(ref activations) == 1,
        $"activations={activations}");

    var other = Path.Combine(root, "single-instance-other");
    Directory.CreateDirectory(other);
    var elsewhere = SingleInstance.Acquire(other);
    Check("a different install runs alongside", elsewhere is not null);
    elsewhere?.Dispose();

    first.Dispose();

    // A crash leaves the socket file behind but not the lock.
    var (_, socketPath) = SingleInstance.PathsFor(install);
    File.WriteAllText(socketPath, "");
    var afterCrash = SingleInstance.Acquire(install);
    Check("a leftover socket from a crashed instance does not block starting", afterCrash is not null);

    var activatedAfterCrash = 0;
    afterCrash!.Listen(() => Interlocked.Increment(ref activatedAfterCrash));
    Check("and the new instance answers later launches", SingleInstance.Acquire(install) is null
        && Volatile.Read(ref activatedAfterCrash) == 1);
    afterCrash.Dispose();

    // The lock files live in the shared runtime directory, not under root, and
    // every run uses fresh install paths — so without this each run leaves two
    // more behind. Safe now that nothing holds them.
    foreach (var dir in new[] { install, other })
    {
        var (lockPath, sock) = SingleInstance.PathsFor(dir);
        File.Delete(lockPath);
        File.Delete(sock);
    }
}

SecurityChecks.Run(root, (label, passed) => Check(label, passed));

Directory.Delete(root, true);
Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;

static DateTimeOffset When(int year, int month, int day, int hour, int minute) =>
    new(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified), TimeSpan.Zero);

// Averages are fractions; comparing them exactly would be testing floating
// point rather than the statistic.
static bool Near(double? actual, double expected) =>
    actual is { } value && Math.Abs(value - expected) < 1e-9;

/// <summary>
/// A WAV of nothing at all, for testing the repeat wiring without filling the
/// room. Written by hand rather than shipped, because a binary asset in the
/// repository for half a second of silence is a poor trade — and .wav is the one
/// format every player on the list can be trusted with.
/// </summary>
static void WriteSilentWav(string path, TimeSpan length)
{
    const int rate = 8000;              // 8 kHz, 8-bit, mono: the smallest thing
    const short channels = 1;           // every one of these players accepts.
    const short bits = 8;

    var samples = (int)(rate * length.TotalSeconds);
    var data = new byte[samples];

    // 8-bit PCM is unsigned, so silence is the midpoint and not zero. Zero here
    // would be a hard negative rail — a click, then quiet.
    Array.Fill(data, (byte)128);

    using var file = File.Create(path);
    using var w = new BinaryWriter(file);

    w.Write("RIFF"u8.ToArray());
    w.Write(36 + data.Length);
    w.Write("WAVE"u8.ToArray());

    w.Write("fmt "u8.ToArray());
    w.Write(16);                        // PCM header length
    w.Write((short)1);                  // PCM, uncompressed
    w.Write(channels);
    w.Write(rate);
    w.Write(rate * channels * bits / 8);
    w.Write((short)(channels * bits / 8));
    w.Write(bits);

    w.Write("data"u8.ToArray());
    w.Write(data.Length);
    w.Write(data);
}

/// <summary>Records what would have reached the user, so silence can be asserted.</summary>
sealed class CountingDelivery(List<(string Label, bool Late)> log) : IAlarmDelivery
{
    public void Deliver(Alarm alarm, bool late) => log.Add((alarm.Label, late));
}
