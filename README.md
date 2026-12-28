<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/hero-dark.svg">
  <img src=".github/readme/hero-light.svg" width="830" alt="DNS Picker: the fastest DNS for your PC, measured, not guessed. A speed test board fills in, then ranks the services. Example results from one PC in Asia, over IPv6: Control D 25 ms, Cloudflare 25 ms, Gcore 29 ms, Cloudflare Security 30 ms, Quad9 33 ms, Google 40 ms, OpenDNS 109 ms, CleanBrowsing Security 122 ms, AdGuard Unfiltered 197 ms, your router 217 ms with only 80% of lookups answered, Quad101 317 ms. Fastest for this PC: Control D.">
</picture>

<p align="center"><b>The fastest DNS for your PC. Measured, not guessed.</b><br>
DNS Picker times Cloudflare, Google, Quad9 and your region's DNS services from your own PC, the way Windows will use them, switches in one click and switches back in one more.</p>

<p align="center"><a href="https://github.com/zaimzamzuri/dns-picker/releases/latest/download/DnsPicker.exe"><img src=".github/readme/download.svg" width="452" height="66" alt="Download DnsPicker.exe: about 140 KB, no installer, Windows 10 and 11"></a></p>

<p align="center">Free and open source (MIT) · one ~140 KB <code>.exe</code>, no installer, nothing running in the background · <a href="https://zaimzamzuri.my/dns-picker/">Website</a> · <a href="../../releases/latest">Latest release</a></p>

<!-- why: made by readme-art/usp/readme.py -->
<p align="center"><a href="https://zaimzamzuri.my/dns-picker/#how"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-1-dark.svg"><img src=".github/readme/why-1-light.svg" width="268" alt="Timed the way Windows asks. From your own PC, and over IPv6 where Windows uses it."></picture></a> <a href="https://zaimzamzuri.my/dns-picker/#really"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-2-dark.svg"><img src=".github/readme/why-2-light.svg" width="268" alt="It shows who really answers. You set 1.1.1.1, but your router still answers? One click fixes it."></picture></a> <a href="https://zaimzamzuri.my/dns-picker/#switch"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-3-dark.svg"><img src=".github/readme/why-3-light.svg" width="268" alt="One click there, one click back. Your old settings are saved before the first change."></picture></a></p>
<!-- /why -->

<p align="center"><img src="docs/screenshot.png" width="520" alt="DNS Picker's window after a test: a stopwatch showing the winner's time, 21 ms; the verdict that the current DNS, Quad9, is as fast as the fastest (Quad9 Unfiltered), so there's no need to change; and 21 DNS services in race lanes, fastest first, each with a bar, its popular and new times and its overall time. Buttons: Switch to Quad9 Unfiltered, and Restore my original DNS."><br>
<sub>The real window after a test on the same PC (a later run than the board above).</sub></p>

Every lookup your PC makes (every website, game server and app) starts with a DNS question. A DNS service that's close to you and answers reliably makes everything feel a little snappier: each new connection starts sooner, though your download speed stays the same. Which one is fastest depends on where you are and on your internet provider, so DNS Picker measures it from your PC instead of guessing.

## <a id="what-it-does"></a>Measured the way Windows asks

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/stats-dark.svg">
  <img src=".github/readme/stats-light.svg" width="830" alt="40 lookups per service, the same names at the same time. About 10 seconds for the whole test, and it starts by itself. Over IPv6 when your connection has it, the way Windows asks. One click to switch, one more to go back.">
</picture>

- **Tests the services that make sense where you are.** Worldwide services (Cloudflare, Google, Quad9, OpenDNS, CleanBrowsing, Control D, AdGuard) plus the ones for your region, picked from the country set in Windows. You can choose another region, or test every region.
- **Tests them the way Windows will use them.** If your connection has IPv6, Windows asks the IPv6 DNS first, so that's what gets timed. Many services are much faster over one than the other.
- **One click to switch** (IPv4 and IPv6 together), **one click to restore** your original settings.
- **Family-safe and ad-blocking services** can be included in the test with one switch. They're never picked for you.
- **Nothing to install.** A single ~140 KB `.exe`. No installer, nothing running in the background.

## Set 1.1.1.1, still not using it?

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/ipv6-dark.svg">
  <img src=".github/readme/ipv6-light.svg" width="830" alt="An example connection. Before: the IPv4 DNS is set by hand to 1.1.1.1, but the IPv6 DNS is still fe80::1, your router, so your router is answering your lookups, over IPv6. After one click on Switch to Control D: IPv4 76.76.2.0 and IPv6 2606:1a40::, both Control D, so Control D answers.">
</picture>

**DNS Picker shows what's really answering your lookups.** A common surprise: you set a DNS service by hand for IPv4, but your router's IPv6 DNS is the one actually being used, because Windows asks IPv6 first. DNS Picker tells you when that's happening, and one click on **Switch to** sets IPv4 and IPv6 together.

## Download and run

1. Download **`DnsPicker.exe`** from the [latest release](../../releases/latest).
2. Double-click it. Windows SmartScreen may say *"Windows protected your PC"*, because the app isn't code-signed. Click **More info**, then **Run anyway**.
3. The speed test starts by itself and takes about 10 seconds.
4. The fastest service is selected for you; click another lane (or use the arrow keys) to pick a different one. **Switch to** *the service* changes your DNS. Windows asks for administrator permission (testing doesn't need it). **Restore my original DNS** puts your previous settings back.

Needs Windows 10 or 11 (it uses the .NET Framework 4 that's built into Windows).

## Reading the results

Each service gets a lane. While the test runs the lanes fill in as the answers arrive; then they're ranked, fastest first.

| In each lane | Meaning |
|---|---|
| **popular** | Typical time for names lots of people look up (google.com, youtube.com, ...). A DNS service usually has these ready. |
| **new** | Typical time for names it has to look up from scratch. Made-up names are used, so nothing is cached. |
| **% answered** | Shown only when some of the 40 lookups got no answer within 1 second. |
| **The big number** | Overall: mostly popular sites, partly new ones, with a penalty for every unanswered lookup. Lower is better, and the bar shows it too (a bar with a break ran off the scale). |
| **IPv4 / IPv6** | Whether it was timed over IPv4 or IPv6, matching what Windows would use on your connection. |
| **now** | The service answering your lookups right now. |

Point at a service for its exact figures: both times to a tenth of a millisecond, how many lookups it answered, and all its addresses.

Every service gets the same names at the same time, so they're compared fairly. Differences of a millisecond or two are noise: if several services are that close, any of them is a good choice, and the app says so.

DNS Picker recommends the fastest service that blocks nothing, or only malware and phishing. It also flags a service that sends mistyped addresses to its own pages (some internet providers do this).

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

**Worldwide:** Cloudflare (and Security), Google, Quad9 (and Unfiltered), OpenDNS, CleanBrowsing Security, Control D (and Malware), AdGuard Unfiltered.

**With "Also test family-safe and ad-blocking services":** Cloudflare Family, OpenDNS FamilyShield, CleanBrowsing Family, AdGuard, AdGuard Family, Control D Ads, Control D Family, plus Yandex Family, CIRA Shield Family and UltraDNS Family in their regions.

Your router's own DNS ("Automatic") is always tested too, so you can see whether switching is worth it.

## Safe to try

<a id="what-it-changes-on-your-pc"></a>**What it changes on your PC:** only the DNS server setting of the network adapters you're connected through (Ethernet or Wi-Fi), for IPv4 and IPv6. It uses Windows' own `netsh` command and then clears the DNS cache. Nothing else is touched.

- Before the first change, your current settings are saved to `%APPDATA%\DnsPicker\original-dns.ini`. **Restore my original DNS** puts exactly those back, including "automatic" where that's what you had.
- On Wi-Fi, the DNS setting applies to every Wi-Fi network you join with that adapter. If a hotel or café login page doesn't show up, restore your original DNS, log in, then switch again.

<a id="privacy"></a>**Privacy:** the speed test sends ordinary DNS questions (popular website names, plus made-up names) straight to the DNS services being tested. Nothing else is sent anywhere: no account, no tracking, no update checks.

## Reference

<details>
<summary><a id="uninstall"></a><b>Uninstall</b></summary>

1. If you switched DNS, click **Restore my original DNS** first (or set DNS back to automatic in Windows settings).
2. Delete `DnsPicker.exe` and the folder `%APPDATA%\DnsPicker`.
</details>

<details>
<summary><a id="build-from-source"></a><b>Build from source</b></summary>

No SDK needed. The C# compiler that ships with Windows (.NET Framework 4) is enough:

```
build.bat
```

This compiles `DnsPicker.cs` into `DnsPicker.exe`, with `app.ico` as its icon (generated on the first build). The code sticks to C# 5 syntax so that this built-in compiler can build it.
</details>

## License

[MIT](LICENSE)
