<p align="center">
  <img src="Phaket/Assets/brand/phaket-sygnet-512.png" alt="Phaket" width="128">
</p>

<h1 align="center">Phaket</h1>

<p align="center">
  <strong>Mody do gier bez grzebania w plikach gry.</strong><br>
  Paczki modów w osobnej piaskownicy, czysta gra zawsze obok, wersja gry dobrana do moda.
</p>

<p align="center">
  <a href="https://github.com/boratsc/Phaket/releases">⬇️ Pobierz</a> ·
  <a href="https://discord.com/channels/1325448057017466930/1518306984468680824">💬 Zgłoś błąd (Discord)</a> ·
  <a href="docs/DEVELOPMENT.md">🛠️ Dla deweloperów</a>
</p>

> ⚠️ **Wczesna alpha (0.1.0-beta.1).** Phaket jest świeży i będzie się zmieniał. Spodziewaj się błędów
> i braków; nic z Twojej gry nie jest zmieniane bez planu i zgody (patrz niżej), ale to wciąż wczesna wersja.

---

## Czym jest Phaket?

Phaket to aplikacja desktopowa dla graczy, którzy chcą grać z modami, a nie naprawiać grę.
Widzi Twoją bibliotekę **Steam** i **Epic Games**, składa z modów **paczkę** i uruchamia ją
**obok** oryginalnej gry. Katalog gry zostaje nietknięty, więc czysta wersja zawsze działa
tak jak dotąd, a gdy coś pójdzie nie tak, wystarczy wybrać „Czysta gra".

<p align="center">
  <img src="docs/images/gry.webp" alt="Biblioteka gier w Phaket" width="760"><br>
  <em>Biblioteka: Twoje gry w jednym miejscu</em>
</p>

---

## Co potrafi?

- **📚 Biblioteka Steam i Epic** — wykrywa zainstalowane gry i pokazuje, które da się modować
- **📦 Paczki modów w piaskownicy** — mody trafiają do osobnej kopii gry, nie do katalogu instalacji
- **🛡️ Czysta gra zawsze obok** — „Czysta gra" i paczki z modami uruchamiasz osobno, jednym kliknięciem
- **🎯 Wersja gry dobrana do moda** — mod wymaga konkretnej wersji gry? Phaket pobiera właśnie ją
  (Steam przez DepotDownloader, Epic przez legendary) do wspólnej pamięci podręcznej
- **🗂️ Katalog modów** — Thunderstore i SusModder w jednym miejscu, z informacją, z którą wersją gry dany mod działa
- **🐧 Windows i Linux** — na Linuksie gry z Windowsa startują przez Proton, z osobnym prefiksem dla każdej paczki
- **💾 Kopie zapisów** — przed zmianami w grze Phaket kopiuje Twoje zapisy, możesz do nich wrócić
- **🔄 Automatyczne aktualizacje** — Velopack, kanały **stabilny** i **beta** do wyboru w Ustawieniach
- **🌍 Polski i angielski** — język przełączasz od razu, bez restartu

<p align="center">
  <img src="docs/images/paczki.webp" alt="Strona gry z paczkami" width="370">
  &nbsp;
  <img src="docs/images/katalog-modow.webp" alt="Katalog modów" width="370"><br>
  <em>Paczki gry i katalog modów</em>
</p>

<p align="center">
  <img src="docs/images/ustawienia.webp" alt="Ustawienia" width="760"><br>
  <em>Ustawienia: język, motyw (ciemny albo jasny), kanał aktualizacji</em>
</p>

---

## Obsługiwane gry

| Gra | Sklepy | Mody |
|---|---|---|
| **Among Us** | Steam, Epic Games | m.in. Town of Us: Mira (BepInEx) |
| **Valheim** | Steam | m.in. mody Thunderstore (BepInEx) |

Kolejne gry dojdą w następnych wydaniach.

---

## Instalacja

Pobierz pliki z [GitHub Releases](https://github.com/boratsc/Phaket/releases).

### Windows 10/11

1. Pobierz **`Phaket-Setup.exe`** (instalator) albo **`Phaket-win-Portable.zip`** (bez instalacji).
2. Uruchom. Phaket nie jest jeszcze podpisany certyfikatem, więc **Windows SmartScreen** może
   pokazać ostrzeżenie „Windows ochronił ten komputer". Kliknij **Więcej informacji → Uruchom mimo to**.
   Pliki wydania możesz sprawdzić sumami SHA-256 z `SHA256SUMS.txt` dołączonego do wydania.
3. Phaket aktualizuje się sam; kanał (stabilny lub beta) zmienisz w **Ustawienia → Aktualizacje**.

### Linux (x64)

1. Pobierz **`Phaket.AppImage`**.
2. Nadaj uprawnienia i uruchom z katalogu użytkownika:
   ```bash
   chmod +x Phaket.AppImage
   ./Phaket.AppImage
   ```
3. Do gier z Windowsa potrzebny jest Proton (np. **Proton Experimental** ze Steam); Phaket go wykrywa.
   Domyślnie używa X11/XWayland; natywny Wayland włączysz zmienną `PHAKET_NATIVE_WAYLAND=1`
   (eksperymentalnie, bez czytników ekranu).

---

## Status i zgłaszanie błędów

Phaket jest we **wczesnej alphie**: część rzeczy jeszcze nie działa, a Windows ma za sobą mniej testów
niż Linux. Znalazłeś błąd albo masz pomysł? Napisz na Discordzie w
[kanale zgłoszeń](https://discord.com/channels/1325448057017466930/1518306984468680824).
Dołącz wersję Phaket (Ustawienia → Aktualizacje), system i krótki opis, co kliknąłeś.

---

## Budowanie ze źródeł

Potrzebujesz [.NET SDK 10](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
dotnet run --project Phaket     # uruchomienie
dotnet test Phaket.slnx         # testy
```

Architektura, testy, wydawanie i ograniczenia: [docs/DEVELOPMENT.md](https://github.com/boratsc/Phaket/blob/0.2-dabrowska-sztygarka/docs/DEVELOPMENT.md),
[docs/RELEASE_RUNBOOK.md](https://github.com/boratsc/Phaket/blob/0.2-dabrowska-sztygarka/docs/RELEASE_RUNBOOK.md).

---

## Licencja

**LGPL-3.0-or-later** — szczegóły w [`LICENSE`](https://github.com/boratsc/Phaket/blob/0.2-dabrowska-sztygarka/LICENSE) i [`NOTICE`](https://github.com/boratsc/Phaket/blob/0.2-dabrowska-sztygarka/NOTICE).
Serwer katalogu (PhaketServer) jest osobnym, zamkniętym projektem.

---

<h1 align="center">Phaket</h1>

<p align="center">
  <strong>Game mods without touching your game files.</strong><br>
  Modpacks in their own sandbox, the vanilla game always next to them, the game version matched to the mod.
</p>

> ⚠️ **Early alpha (0.1.0-beta.1).** Expect bugs and missing pieces. Phaket never changes your game
> folder without a plan and your consent, but this is still an early release.

## What is Phaket?

Phaket is a desktop app for players who want to play with mods instead of repairing their game. It sees
your **Steam** and **Epic Games** library, builds a **modpack** from mods and launches it **next to** the
original game. Your game folder stays untouched, so the vanilla game keeps working, and "Vanilla" is one
click away when something breaks.

## Features

- **Steam and Epic library** — detects installed games and which of them can be modded
- **Modpacks in a sandbox** — mods go into a separate copy of the game, never into your install
- **Vanilla always available** — launch "Vanilla" or any modpack separately with one click
- **Game version matched to the mod** — if a mod needs a specific game build, Phaket fetches exactly that
  one (Steam via DepotDownloader, Epic via legendary) into a shared cache
- **Mod catalog** — Thunderstore and SusModder in one place, showing which game version a mod works with
- **Windows and Linux** — on Linux, Windows games run through Proton with a separate prefix per modpack
- **Save backups** — Phaket copies your saves before changing anything
- **Automatic updates** — Velopack, **stable** and **beta** channels selectable in Settings
- **Polish and English** — switch language instantly

## Supported games

Among Us (Steam, Epic Games) and Valheim (Steam). More games will follow.

## Installation

Download from [GitHub Releases](https://github.com/boratsc/Phaket/releases).

- **Windows 10/11:** `Phaket-Setup.exe` (installer) or `Phaket-win-Portable.zip`. The app is not yet
  code-signed, so **Windows SmartScreen** may warn you: click **More info → Run anyway**. Verify files with
  `SHA256SUMS.txt` from the release.
- **Linux (x64):** `Phaket.AppImage` — `chmod +x Phaket.AppImage && ./Phaket.AppImage`. Windows games need
  Proton (e.g. Proton Experimental from Steam). X11/XWayland by default; native Wayland is experimental
  (`PHAKET_NATIVE_WAYLAND=1`).

## Status and bug reports

Early alpha; Windows has seen less testing than Linux. Report bugs in the Discord
[reports channel](https://discord.com/channels/1325448057017466930/1518306984468680824) with your Phaket
version (Settings → Updates), OS and what you clicked.

## Building from source

Requires [.NET SDK 10](https://dotnet.microsoft.com/download/dotnet/10.0): `dotnet run --project Phaket`,
`dotnet test Phaket.slnx`. More in [docs/DEVELOPMENT.md](https://github.com/boratsc/Phaket/blob/0.2-dabrowska-sztygarka/docs/DEVELOPMENT.md).

## License

**LGPL-3.0-or-later** — see [`LICENSE`](https://github.com/boratsc/Phaket/blob/0.2-dabrowska-sztygarka/LICENSE) and [`NOTICE`](https://github.com/boratsc/Phaket/blob/0.2-dabrowska-sztygarka/NOTICE). The catalog server (PhaketServer)
is a separate proprietary project.
