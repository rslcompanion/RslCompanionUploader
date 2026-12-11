# Promo slot — sketch

A small self-served banner in the uploader: tips, RSL Helper news, a support link, and hand-picked
partners. It rotates on every **successful** upload. No ad network, no third-party script, no
tracking, and nothing about the user leaves the machine to pick what's shown.

---

## 1. Server (RaidTools): `GET /api/uploader/promos`

Anonymous and cacheable, with no auth header. That matters: fetching the feed must never say who
is asking.

```json
{
  "version": 3,
  "items": [
    { "id": "tip-great-hall",  "kind": "tip",     "text": "Great Hall bonuses now show per champion in RSL Helper.", "cta": "Take a look", "url": "https://rslcompanion.com/champions" },
    { "id": "feat-gear-opt",   "kind": "feature", "text": "New: gear optimizer beta.",                          "cta": "Try it",      "url": "https://rslcompanion.com/optimizer" },
    { "id": "support-kofi",    "kind": "support", "text": "RSL Companion is free and ad-free. Keep it that way?", "cta": "Support",     "url": "https://ko-fi.com/…" },
    { "id": "partner-xyz",     "kind": "sponsor", "text": "Clan boss guides by <creator>.",                     "cta": "Watch",       "url": "https://rslcompanion.com/go/partner-xyz",
      "startsAt": "2026-10-01T00:00:00Z", "endsAt": "2026-10-31T23:59:59Z", "weight": 2 }
  ]
}
```

Rules:

- **`kind`** drives the label. `sponsor` always renders as **"Partner"**, and the others render
  with no label. The client decides the label, not the feed, so a sponsor can't be shown unlabelled.
- **`url` must be `https`.** The client enforces this (§3), because it gets passed to `Process.Start`.
- **Sponsor links go through `/go/{id}`** on your own domain. The server counts the click
  anonymously (id + day, no IP stored) and 302s to the partner. That gives you a number to show a
  sponsor without the partner's tracking ever running inside the app.
- **Text only in v1.** No images, so nothing loads from a host you don't control. If you add icons
  later, allow only `rslcompanion.com` URLs and have the C# side inline them as `data:` URIs.

---

## 2. `AppConfig` / `appsettings.json`

```jsonc
"Endpoints": {
  …
  "Promos": "/api/uploader/promos"
}
```

```csharp
public string PromosEndpoint { get; init; } = "/api/uploader/promos";
// Load(): PromosEndpoint = … Str(ep, "Promos", def.PromosEndpoint) …
```

---

## 3. `PromoFeed.cs` (new, public repo, outside `#if EXTRACTION`)

```csharp
namespace RslCompanionUploader;

public sealed record Promo(string Id, string Kind, string Text, string? Cta, string Url,
                           DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, int Weight = 1);

/// <summary>
/// Self-served tips/news/partner lines for the promo slot. Fetched anonymously, cached to disk so a
/// launch with no network still has something, and never allowed to fail anything else.
/// </summary>
public static class PromoFeed
{
    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RslCompanion", "promos.json");

    private static IReadOnlyList<Promo> _items = LoadCache();

    public static async Task RefreshAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            // No Authorization header — see §1.
            var body = await http.GetStringAsync(url, ct);
            var items = Parse(body);
            if (items.Count == 0) return;          // an empty feed never wipes a good cache
            _items = items;
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            await File.WriteAllTextAsync(CachePath, body, ct);
        }
        catch { /* offline, 404, garbage: keep what we had */ }
    }

    /// <summary>Active items, each repeated <c>Weight</c> times, in feed order.</summary>
    public static IReadOnlyList<Promo> Rotation()
    {
        var now = DateTimeOffset.UtcNow;
        return _items
            .Where(p => (p.StartsAt is null || p.StartsAt <= now) && (p.EndsAt is null || p.EndsAt > now))
            .SelectMany(p => Enumerable.Repeat(p, Math.Clamp(p.Weight, 1, 5)))
            .ToList();
    }

    public static Promo? Find(string id) => _items.FirstOrDefault(p => p.Id == id);

    private static IReadOnlyList<Promo> Parse(string json)
    {
        // …System.Text.Json into a DTO, then drop anything unsafe:
        //   - url not an absolute https Uri          → dropped (it reaches Process.Start)
        //   - kind not in tip|feature|support|sponsor → dropped
        //   - text empty or > 140 chars               → dropped
        return /* filtered list */ Array.Empty<Promo>();
    }

    private static IReadOnlyList<Promo> LoadCache()
    {
        try { return File.Exists(CachePath) ? Parse(File.ReadAllText(CachePath)) : Array.Empty<Promo>(); }
        catch { return Array.Empty<Promo>(); }
    }
}
```

---

## 4. `UserSettings.cs`

```csharp
/// <summary>Help ▸ Show tips and news. On by default: it sends nothing and reads nothing,
/// so there's no consent to ask for, only a preference to respect.</summary>
[JsonPropertyName("showPromos")]
public bool ShowPromos { get; set; } = true;

/// <summary>Where the rotation is, so it carries on across launches instead of always
/// opening on item 0.</summary>
[JsonPropertyName("promoCursor")]
public int PromoCursor { get; set; }
```

**Installer:** add `promos.json` to the `[UninstallDelete]` list next to `hero_base_stats.json`.
It's fetched, not earned, so the same reasoning applies.

---

## 5. `AppShell.cs`

**State:**

```csharp
private object? _promo;   // { id, label, text, cta } or null. The URL deliberately stays in C#.

public void SetPromo(Promo? p)
{
    _promo = p is null ? null : new
    {
        id = p.Id,
        label = p.Kind == "sponsor" ? "Partner" : null,
        text = p.Text,
        cta = p.Cta ?? "Learn more",
    };
    PushState();
}
// PushState(): add  promo = _promo,
```

**Bridge.** Add two actions. The page sends an **id**, not a URL, so a page (or a feed) can't make
the app open anything the C# side didn't validate:

```csharp
public event Action<string>? PromoOpenRequested;
public event Action? PromoDismissRequested;
…
case "openPromo" when root.TryGetProperty("id", out var pid) && pid.GetString() is string id:
    PromoOpenRequested?.Invoke(id); break;
case "dismissPromo": PromoDismissRequested?.Invoke(); break;
```

**Markup.** Put it inside `#actionBar`, next to "Open RSL Helper". The bar is already the
"go to the website" strip, so the slot doesn't push the accounts grid around:

```html
<div id='actionBar'>
  <div id='promo'><span class='lbl'></span><span class='txt'></span>
    <button class='cta' type='button'></button>
    <button class='x' type='button' aria-label='Hide'>&times;</button></div>
  <button id='openHelper' type='button'>Open RSL Helper</button>
</div>
```

```css
#actionBar { display:flex; align-items:center; gap:12px; }
#promo { flex:1 1 auto; display:none; align-items:center; gap:8px; min-width:0;
         font-size:12px; opacity:.85; transition:opacity .25s; }
#promo .txt { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
#promo .lbl { font-size:10px; text-transform:uppercase; letter-spacing:.05em;
              border:1px solid var(--line); border-radius:3px; padding:0 4px; opacity:.7; }
#promo .lbl:empty { display:none; }
#promo .x { border:none; background:none; color:inherit; opacity:.5; cursor:pointer; }
#promo.swap { opacity:0; }   /* a quick fade when the item changes */
```

```js
var shownPromoId = null;
function renderPromo() {
  var el = $('promo'), p = state.promo;
  if (!p) { el.style.display = 'none'; shownPromoId = null; return; }
  el.style.display = 'flex';
  if (p.id === shownPromoId) return;            // state pushes are frequent; only re-text on change
  shownPromoId = p.id;
  el.classList.add('swap');
  setTimeout(function(){
    el.querySelector('.lbl').textContent = p.label || '';
    el.querySelector('.txt').textContent = p.text;   // textContent: feed text is never HTML
    el.querySelector('.cta').textContent = p.cta;
    el.classList.remove('swap');
  }, 150);
}
// render(): call renderPromo() alongside renderBanners()
$('promo').querySelector('.cta').onclick = function(){
  if (state.promo) window.chrome.webview.postMessage({ type:'openPromo', id: state.promo.id });
};
$('promo').querySelector('.x').onclick = function(){
  window.chrome.webview.postMessage({ type:'dismissPromo' });
};
```

---

## 6. `MainForm.cs`

```csharp
/// <summary>Hidden by × until the next accepted upload brings a fresh one.</summary>
private bool _promoDismissed;

private void ShowCurrentPromo()
{
    var rot = PromoFeed.Rotation();
    if (!UserSettings.Current.ShowPromos || _promoDismissed || rot.Count == 0) { _shell.SetPromo(null); return; }
    _shell.SetPromo(rot[UserSettings.Current.PromoCursor % rot.Count]);
}

/// <summary>Called after an upload RSL Companion accepted. That's the moment the user is looking
/// at the window, and it keeps the rotation tied to use rather than to a timer.</summary>
private void AdvancePromo()
{
    var s = UserSettings.Current;
    s.PromoCursor = (s.PromoCursor + 1) & int.MaxValue;
    s.Save();
    _promoDismissed = false;
    ShowCurrentPromo();
}
```

Wire-up:

```csharp
// constructor
_shell.PromoOpenRequested += id => { if (PromoFeed.Find(id) is { } p) OpenUrl(p.Url); };
_shell.PromoDismissRequested += () => { _promoDismissed = true; _shell.SetPromo(null); };

// OnLoad: show the cached promo immediately, refresh in the background.
// Not tied to sign-in, the same way the update check isn't.
ShowCurrentPromo();
_ = Task.Run(async () =>
{
    await PromoFeed.RefreshAsync(Http, _config.ApiBaseUrl + _config.PromosEndpoint, _refreshCts.Token);
    BeginInvoke(ShowCurrentPromo);
});

// ExportAccountAsync, inside the existing success branch:
if (result.Success)
{
    AdvancePromo();
    await LoadAccountsAsync();
}
```

Help menu: add a **Show tips and news** checked item that toggles `ShowPromos`, `Save()`s, and
calls `ShowCurrentPromo()`. Same shape as *Check for updates automatically*.

Refresh cadence: once per launch is enough. If you want a window left open all day to pick up
new items, add `PromoFeed.RefreshAsync` to `PollAccountsAsync` every 12th tick (hourly).

---

## 7. Choices worth keeping (for CLAUDE.md)

- **Rotates on an accepted upload, never on a timer.** A moving banner beside the grid would
  pull attention from the export button. Once per sync, when the user is already looking, is the
  point.
- **The page never posts a URL for the promo, only an id.** `OpenUrl` is `Process.Start`, so the
  URL is validated as `https` once in `PromoFeed.Parse`, and only C# resolves id to URL.
- **The fetch is anonymous.** No auth header, and no account or build info in the query. Picking
  what to show must never depend on who's looking.
- **Sponsors are always labelled "Partner",** and the label comes from `kind` on the client, so
  the feed can't turn it off.
- **No images and no third-party hosts in v1.** Sponsor clicks are counted by the `/go/{id}`
  redirect on your own server, anonymously.
- **Failure is invisible.** Offline, 404 or a bad feed falls back to the cached copy, or to no
  slot at all. The promo slot never logs at the user level.

CLAUDE.md edits: the bridge action list goes from seven to nine (`openPromo`, `dismissPromo`),
add the `Endpoints.Promos` row to the Config table, and add `promos.json` to the uninstall
paragraph.

---

## Build order

1. Server endpoint + `/go/{id}` redirect, seeded with 3–4 `tip`/`feature` items.
2. `PromoFeed` + settings + config.
3. `AppShell` slot + bridge actions.
4. `MainForm` wiring + Help menu toggle.
5. Installer uninstall entry + CLAUDE.md.
6. Add `support`, then `sponsor` items once the slot has been live for a release.
