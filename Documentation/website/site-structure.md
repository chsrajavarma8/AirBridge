# Website structure and SEO plan

## Pages

| Path | Source file | Purpose |
| --- | --- | --- |
| `/` | `index.md` | Home: what AirBridge is, three steps, download buttons |
| `/features` | `features.md` | Full feature list |
| `/how-it-works` | `how-it-works.md` | Step-by-step explanation |
| `/security` | `security.md` | Security in simple words |
| `/download` | `download.md` | Downloads, requirements, checksums, warnings |
| `/install` | `install.md` | Install guides for Windows, macOS, Ubuntu and iPhone |
| `/firewall` | `firewall.md` | Firewall guides with all commands |
| `/build` | `build.md` | Build from source |
| `/troubleshooting` | `troubleshooting.md` | Fixes for common problems |
| `/faq` | `faq.md` | Frequently asked questions |
| `/open-source` | `open-source.md` | Source code, contributing, licenses |
| `/about` | `about.md` | About the developer |
| `/privacy` | `privacy.md` | Privacy Policy |
| `/terms` | `terms.md` | Terms of Use |
| `/cookies` | `cookies.md` | Cookie Policy |

**Header navigation:** Features · How it works · Security · Download · FAQ · GitHub
**Footer:** Install · Firewall · Troubleshooting · Build · Open source · About · Privacy · Terms · Cookies · © 2026 Chekuri Satyanarayana Raja Varma

## SEO

**Title template:** `<Page> — AirBridge: private Wi-Fi file sharing for iPhone and PC`

**Meta descriptions (≤ 155 characters):**

- Home: "Send photos, videos and files between your iPhone and computer over your own Wi-Fi. Encrypted, no cloud, no account. Free and open source."
- Features: "End-to-end encryption, safe pairing, full-quality transfers, Quick Save and more. See everything AirBridge can do."
- Security: "How AirBridge keeps your files private: local-only connections, end-to-end encryption and verified copies."
- Download: "Download AirBridge for Windows, macOS and Ubuntu. Verify your download with SHA-256 checksums."
- FAQ: "Answers to common questions about AirBridge: accounts, encryption, file limits, privacy and more."

**Primary keywords:** iPhone to PC file transfer, transfer files iPhone to Windows without cable, Wi-Fi file sharing, AirDrop alternative for Windows, private file transfer, local file sharing.

**On-page:**

- One `<h1>` per page matching the title; descriptive `<h2>` sections.
- Descriptive link text ("Download for Windows"), never "click here".
- Alt text for every screenshot describing what it shows.
- Canonical URL on every page; `sitemap.xml` listing all pages; `robots.txt` allowing all.
- Open Graph and Twitter Card tags: title, description, a 1200×630 preview image.
- Structured data on the home page: `SoftwareApplication` (name, operatingSystem "Windows, macOS, Linux", applicationCategory "UtilitiesApplication", offers price 0, license MIT, author "Chekuri Satyanarayana Raja Varma").
- FAQ page with `FAQPage` structured data from `faq.md`.
- Fast and light: static pages, compressed images, no third-party scripts, no tracking — consistent with the Cookie Policy (no cookies at all).
- Accessible: sufficient contrast, keyboard navigation, `lang` attribute, readable font sizes.

**Placeholders to fill in before launch:** website domain, preview image, screenshots, developer biography and photo.
