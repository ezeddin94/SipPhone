# 📞 SipPhone – SIP Diagnostic Tool

A Windows desktop tool for finding out **why VoIP doesn't work**. It registers with a PBX or talks to another phone directly, records every SIP message, places test calls with live RTP statistics and explains what went wrong in plain language.

Built with **.NET 10**, **Windows Forms** and [**SIPSorcery**](https://github.com/sipsorcery-org/sipsorcery).

![C#](https://img.shields.io/badge/C%23-512BD4?logo=dotnet&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![Windows Forms](https://img.shields.io/badge/Windows%20Forms-0078D4?logo=windows&logoColor=white)
![SIPSorcery](https://img.shields.io/badge/SIPSorcery-10.0-2b7489)
![SIP](https://img.shields.io/badge/SIP%20%2F%20SDP%20%2F%20RTP-555)

## ✨ Features

| | |
|---|---|
| 🔎 **Connectivity tests** | DNS lookup, OPTIONS ping with round-trip time and loss, registration test (incl. separate auth user) |
| 📜 **SIP trace** | Every request and response with timestamp, direction, CSeq, Call-ID and SDP codecs; raw message view; filter by dialog; retransmissions highlighted |
| 🪜 **Call flow** | Ladder diagram per dialog, generated from the trace |
| 📞 **Test calls** | Call, answer, reject, cancel, hold, mute, DTMF keypad – with microphone and speaker |
| 📊 **RTP statistics** | Codec, packets sent/received, packet loss from sequence numbers, interarrival jitter (RFC 3550), out-of-order packets, the remote side's view from RTCP reports, NAT detection |
| 🧠 **Analysis** | Turns the raw data into findings: wrong credentials, 403/404/488/5xx, unanswered requests, private IP sent to a public server, one-way audio, high loss or jitter, RTP timeout |
| 📝 **Report** | Save everything as HTML or plain text, or copy it to the clipboard for a support ticket (the password is never included) |

Works against a **PBX/registrar** (Asterisk, 3CX, FRITZ!Box, …) and **peer-to-peer** (leave the server empty and call an IP address, e.g. a PhonerLite on another PC).

## 🖥️ The four tabs

**Tests** – run DNS, OPTIONS and registration with one click (*Alle Tests*). Results are colour-coded, details on the right, the analysis at the bottom.

**Anruf** – place or receive a test call. The live statistics update every second:

```
Codec                 PCMA/8000
RTP empfangen         1 503 Pakete (234.8 KB)
Paketverlust          2 von 1 505 (0.13 %)
Jitter                3.2 ms (max 7.9 ms)
RTP-Ziel laut SDP     192.168.1.20:40012
RTP kommt von         192.168.1.20:40012
Gegenstelle: Verlust  0.0 % (gesamt 0)
```

**SIP-Trace** – all messages of all dialogs; select one to see the raw text.

**Call-Flow** – the ladder diagram of a dialog:

```
                          Lokal                    192.168.1.20:5060
                             |                             |
23:02:18.740                 |────── INVITE (SDP) ────────►|
23:02:18.746                 |◄─────── 100 Trying ─────────|
23:02:18.793                 |◄─────── 180 Ringing ────────|
23:02:19.145                 |◄────── 200 Ok (SDP) ────────|
23:02:19.151                 |──────────── ACK ───────────►|
23:02:24.796                 |──────────── BYE ───────────►|
23:02:24.797                 |◄───────── 200 Ok ───────────|
```

## 🚀 Getting started

Requirements: Windows 10 1809 or newer, .NET 10 SDK.

```bash
git clone https://github.com/ezeddin94/SipPhone.git
cd SipPhone
dotnet run --project src/SipPhone
```

Or open `SipPhone.slnx` in Visual Studio and press F5.

1. Enter **server**, **user** and **password** (or leave the server empty for peer-to-peer).
2. Keep the local port at **5070** if a softphone on the same PC already uses 5060.
3. Click **Übernehmen & starten**, then **Alle Tests**.
4. Switch to **Anruf** for a test call, then save the report via **Datei → Bericht speichern**.

Settings are stored in `%APPDATA%\SipPhone\settings.json`; the password is encrypted with Windows DPAPI for the current user.

## 🧩 Project structure

```
src/
├── SipPhone.Core/            platform-independent logic (net10.0)
│   ├── SipEngine.cs          SIP transport, DNS, OPTIONS ping, registration
│   ├── CallManager.cs        test calls with SIPUserAgent, setup timing
│   ├── RtpMonitor.cs         loss, jitter (RFC 3550), RTCP remote view
│   ├── SipTracer.cs          records every SIP message
│   ├── CallFlowRenderer.cs   text ladder diagram
│   ├── Analyzer.cs           findings in plain language
│   └── ReportBuilder.cs      HTML and text report
└── SipPhone/                 Windows Forms UI (net10.0-windows)
    ├── MainForm*.cs          window and tabs
    ├── WindowsAudio.cs       microphone/speaker via SIPSorceryMedia.Windows
    └── SettingsStore.cs      settings with DPAPI-protected password
```

The core library has no Windows dependency, so the SIP logic can be tested anywhere: two in-process SIPSorcery peers and a fake registrar were used to verify calls, DTMF, hold, cancel, reject, registration with digest auth and the analyzer.

## ⚠️ Note

Use it only on networks and accounts you are allowed to test. The SIP trace contains digest hashes and phone numbers – check a report before sharing it.
