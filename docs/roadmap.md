# AACpipe roadmap

This roadmap records the maintainer's direction, not a commitment to a release
date, specific platform or implementation. The current build is still labelled
`0.1.0-preview.1`; calling its product scope **v1** does not rename the package
or mean that it has been published.

## v1: private-network proof of concept

Keep the current Windows Publisher and Grid bridge with the zero-install partner
browser. The optional OCR companion remains separate and experimental. The
goal is to explore partner-screen use and interoperability, not to promise
protection against an active network attacker.

- Use only trusted private networks or a suitably protected AAC-device hotspot;
  no internet connection or router is required in principle. Hotspot behavior
  without internet still needs testing on the actual devices.
- Keep `.local` discovery and IP-address fallback links. Neither makes the
  HTTP-delivered page trustworthy.
- Display and retain clear security disclaimers: an active network attacker can
  replace the HTTP receiver page, steal pairing credentials, and read or alter
  messages. Do not rely on AACpipe for confidential communication or expose
  it to the internet or untrusted public/guest networks.
- Complete the outstanding real-device, Grid, hotspot and installation checks
  in the [acceptance matrix](acceptance-tests.md), and the applicable
  [publication checklist](release-checklist.md). Calling this v1 does not
  mark those checks as passed or authorize publication.

No HTTPS, native receiver or Bluetooth implementation is required to meet this
restricted proof-of-concept scope. Do not claim that v1 is secure against an
active local attacker; see the [security review](security-review.md).

## Future options: native receiver and stronger pairing

Investigate an **optional installed partner receiver app** as an alternative to
the browser, not a replacement for the user's existing AAC app. Its possible
platforms, scope and priority are undecided. Retain the browser as a distinct
option unless a later decision changes that.

A native receiver could authenticate a Publisher identity supplied through an
out-of-band QR code, then establish TLS directly over a local IP network. A
prototype needs to establish:

- Generation and secure storage of a unique Publisher identity; QR verification
  of that identity; TLS certificate/public-key pinning and rejection of changed
  or untrusted identities without silently falling back to HTTP.
- Pairing, revocation, key rotation/recovery and Publisher reinstall/migration,
  including clear user confirmation when identity changes.
- Offline discovery and reconnection on trusted Wi-Fi and hotspot networks,
  including `.local` failure and IP-address changes.
- Equivalent text, clear, speak, one-time/permanent pairing, accessibility and
  privacy behavior, and coexistence with the current browser where appropriate.
- Threat model and independent security review, including first-pairing QR
  authenticity, replay, device compromise and safe failure behavior. Pinning
  does not protect a compromised device or an attacker-controlled QR code.

An alternative future browser-compatible HTTPS/WSS route is possible, but
requires a practical trusted-certificate, hostname, offline resolution and
renewal strategy for both `.local` and IP fallback use cases; it must not rely
on users dismissing certificate warnings. A native app is not automatically
required if a viable browser solution is found.

## Future option: Bluetooth

Investigate Bluetooth, likely Bluetooth Low Energy, as a **separate optional
transport**. It could be combined with an installed receiver, but neither a native
app nor Bluetooth is dependent on choosing the other. Bluetooth does not
automatically provide the identity guarantees of QR-pinned TLS.

Before deciding to implement it:

- Check Windows AAC-device radio/driver support, including the required BLE
  roles, and the actual Android/iOS or dedicated-receiver capabilities.
- Prototype discovery, permissions, pairing UX, reconnect, range, background
  behavior and battery use on representative hardware.
- Define message framing, size limits, ordering, retries, disconnect/clear
  behavior and compatibility with the existing protocol's semantics.
- Design and review authenticated key establishment, encryption, revocation and
  downgrade resistance for BLE; evaluate reuse of existing protocol components
  rather than assuming TLS runs unchanged over BLE.
- Assess native-app requirements and browser limitations, particularly iOS,
  before promising a zero-install experience.

## Suggested sequencing and decisions

1. **Validate v1 first:** run the physical [acceptance tests](acceptance-tests.md)
   and review usability/security-disclaimer feedback. In particular, determine
   whether a Windows hotspot without internet works reliably for target users.
2. **Choose priorities:** decide whether improved protection, no manual Wi-Fi
   join, zero-install access, dedicated hardware, or platform coverage matters
   most. Decide whether work is a native *partner receiver*, a full AAC app, or
   both; a full AAC authoring application is not specified here.
3. **Prototype, then decide:** compare a native pinned-TLS receiver, browser
   HTTPS and BLE against setup effort, compatibility, cost and offline operation.
   Record supported platforms, identity lifecycle and whether browser and native
   receivers can share channels before committing to a design.
4. **Implement only after review:** specify the protocol and migration story,
   test real hardware and failure cases, and obtain security review. Preserve
   the existing trusted-network v1 path unless a later decision explicitly
   changes or retires it; never silently downgrade a secure connection to HTTP.

A future release may claim protection against an active network attacker only
after an authenticated bootstrap and transport appropriate to the chosen path
are implemented, reviewed and tested. Publication and version numbering remain
separate maintainer decisions.
