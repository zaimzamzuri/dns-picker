<p align="center"><img src="docs/mark.svg" width="80" height="80" alt=""></p>

<h1 align="center">DNS Picker</h1>

<p align="center"><b>The fastest DNS for your PC. Measured, not guessed.</b><br>
Times Cloudflare, Google, Quad9 and your region's DNS services from your own PC, the way Windows will use them, switches in one click and switches back in one more.</p>

<p align="center"><a href="https://github.com/zaimzamzuri/dns-picker/releases/latest/download/DnsPicker.exe"><b>Download DnsPicker.exe</b></a> · <a href="https://zaimzamzuri.github.io/dns-picker/">Website</a> · about 100 KB, free and open source, Windows 10 and 11</p>

<p align="center"><img src="docs/screenshot.png" width="560" alt="DNS Picker window with speed test results"></p>

Every lookup your PC makes (every website, game server and app) starts with a DNS question. A DNS service that's
close to you and answers reliably makes everything feel a little snappier. Which one is fastest depends on where you
are and on your internet provider, so DNS Picker measures it from your PC instead of guessing.

## What it does

- **Tests the services that make sense where you are.** Worldwide services (Cloudflare, Google, Quad9, OpenDNS,
  CleanBrowsing, Control D, AdGuard) plus the ones for your region, picked from the country set in Windows.
  You can choose another region, or test every region.
- **Tests them the way Windows will use them.** If your connection has IPv6, Windows asks the IPv6 DNS first, so
  that's what gets timed. Many services are much faster over one than the other.
- **Shows what's really answering your lookups.** A common surprise: you set a DNS service by hand for IPv4, but
  your router's IPv6 DNS is the one actually being used. DNS Picker tells you when that's happening.
- **One click to switch** (IPv4 and IPv6 together), **one click to restore** your original settings.
- Family-safe and ad-blocking services can be included in the test with a checkbox. They're never picked for you.
- A single ~100 KB `.exe`. No installer, nothing running in the background.

## Download and run

1. Download **`DnsPicker.exe`** from the [latest release](../../releases/latest).
2. Double-click it. Windows SmartScreen may say *"Windows protected your PC"*, because the app isn't code-signed.
   Click **More info**, then **Run anyway**.
3. The speed test starts by itself and takes about 10 seconds.
4. To switch, select a service and click **Use selected DNS**. Windows asks for administrator permission.
   **Restore my original DNS** puts your previous settings back.

Needs Windows 10 or 11 (it uses the .NET Framework 4 that's built into Windows).

## Reading the results

| Column | Meaning |
|---|---|
| **Popular sites** | Typical time for names lots of people look up (google.com, youtube.com, ...). A DNS service usually has these ready. |
| **New sites** | Typical time for names it has to look up from scratch. Made-up names are used, so nothing is cached. |
| **Answered** | How many of the 40 lookups got an answer within 1 second. |
| **Overall** | Mostly popular sites, partly new ones, with a penalty for every unanswered lookup. Lower is better. |
| **Via** | Whether it was timed over IPv4 or IPv6, matching what Windows would use on your connection. |

Every service gets the same names at the same time, so they're compared fairly. Differences of a millisecond or two
are noise: if several services are that close, any of them is a good choice, and the app says so.

DNS Picker recommends the fastest service that blocks nothing, or only malware and phishing. It also flags a service
that sends mistyped addresses to its own pages (some internet providers do this).

## Services by region

Everyone gets the worldwide services. Each region adds its own:

| Region | Extra services |
|---|---|
| Asia | Quad101 (Taiwan), DNS.SB, Gcore |
| China | AliDNS, DNSPod (Tencent) |
| Europe | DNS4EU, DNS4EU Protective, DNS.WATCH, CZ.NIC ODVR, DNS.SB, Gcore, Hurricane Electric |
| Russia and nearby | Yandex |
| North America | CIRA Canadian Shield (and Protected), UltraDNS (and Threat Protection), Hurricane Electric |
| Latin America | UltraDNS (and Threat Protection) |
| Middle East and Africa, Oceania | the worldwide services already have servers nearby |

**Worldwide:** Cloudflare (and Security), Google, Quad9 (and Unfiltered), OpenDNS, CleanBrowsing Security,
Control D (and Malware), AdGuard Unfiltered.

**With "Also test family-safe and ad-blocking services":** Cloudflare Family, OpenDNS FamilyShield,
CleanBrowsing Family, AdGuard, AdGuard Family, Control D Ads, Control D Family, plus Yandex Family, CIRA Shield Family and UltraDNS Family in their
regions.

Your router's own DNS ("Automatic") is always tested too, so you can see whether switching is worth it.

## What it changes on your PC

Only the DNS server setting of the network adapters you're connected through (Ethernet or Wi-Fi), for IPv4 and
IPv6. It uses Windows' own `netsh` command and then clears the DNS cache. Nothing else is touched.

- Before the first change, your current settings are saved to `%APPDATA%\DnsPicker\original-dns.ini`.
  **Restore my original DNS** puts exactly those back, including "automatic" where that's what you had.
- On Wi-Fi, the DNS setting applies to every Wi-Fi network you join with that adapter. If a hotel or café login
  page doesn't show up, restore your original DNS, log in, then switch again.

## Privacy

The speed test sends ordinary DNS questions (popular website names, plus made-up names) straight to the DNS services
being tested. Nothing else is sent anywhere: no account, no tracking, no update checks.

## Uninstall

1. If you switched DNS, click **Restore my original DNS** first (or set DNS back to automatic in Windows settings).
2. Delete `DnsPicker.exe` and the folder `%APPDATA%\DnsPicker`.

## Build from source

No SDK needed. The C# compiler that ships with Windows (.NET Framework 4) is enough:

```
build.bat
```

This compiles `DnsPicker.cs` into `DnsPicker.exe`, with `app.ico` as its icon (generated on the first build).
The code sticks to C# 5 syntax so that this built-in compiler can build it.

## License

[MIT](LICENSE)
