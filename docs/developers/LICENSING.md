# Licensing & Activations

[English](LICENSING.md) · [Português](../../pt-BR/docs/developers/LICENSING.md)

[Home](../../README.md) · [Developer Guide](../DEVELOPERS.md) · [SDK](SDK.md) · [Licensing](LICENSING.md) · [Commerce](COMMERCE.md) · [Releases](RELEASES.md) · [DCTL](DCTL.md) · [MIDI](MIDI.md)

## 1. Pluggable Licensing Architecture

The platform separates license management from release delivery, updates, and desktop installation. A product can run on the native OpenKey stack or pair an external licensing SDK with the MCNexus desktop application:

- **OpenKey (native):** issues free and commercial keys (`Beta`, `Demo`, `Trial`, and `Full`), enforces configurable seat limits, supports self-service machine deactivation, and connects directly to Nexus Commerce and the Account Portal (`account.mcnexus.app`). For C/C++ integration details, see [SDK (NexKeyRuntime)](SDK.md).
- **Cryptlex (in production):** alternative backend for products already using Cryptlex's own SDK and issuer. Products are sold and issued through the developer's own channel while MCNexus handles native desktop installation, 1-click updates, and rollback.
- **External license engines and custom SDKs (roadmap):** decoupled connector allowing teams to integrate proprietary or third-party licensing SDKs without replacing the library embedded in their product.

## 2. Editions & Channel Enforcement

OpenKey natively supports four license editions and enforces release channel isolation on the server:

- **`Beta`:** isolated to invited prerelease testers (`beta` channel only) and blocked from checkout issuance by policy.
- **`Demo`:** unlimited evaluation without expiration; the product reads the active edition from the SDK snapshot to apply a watermark or feature cap.
- **`Trial`:** full functionality with a countdown starting on first machine activation for the configured trial duration.
- **`Full`:** perpetual or subscription access. Production licenses (`Full`, `Trial`, `Demo`) strictly receive `stable` releases.

## 3. Offline Window & Air-Gap Envelopes (.req / .resp)

Every signed Ed25519 activation certificate carries two independent deadlines:

- **Background renewal window:** when the SDK starts attempting to refresh the certificate in the background (default 24 hours).
- **Hard offline limit:** the offline deadline enforced locally by the SDK (default 30 days, configurable up to 365 days). The issuer ensures the offline window always covers multiple renewal attempts.

For workstations with zero network access, export a signed JSON activation request (`.req`), sign it via the Account Portal, gateway, or developer recovery key into a `.resp` envelope, and import it offline. Seat release uses the same file-based deactivation proof path.

## 4. Render-Safe Archival

Allows finished projects to be reopened, rendered, and archived without a watermark and without network access on machines with an active `Demo` license (including after a subscription ends and downgrades to `Demo`). Projects saved under an active license render clean and offline without transmitting images, timelines, or parameter values; machines with no active license remain in bypass. Changing any parameter or applying the plugin to new clips requires an active license.

## 5. Signing Keyrings (4 Slots) & Recovery Authority

Each tenant keyring holds up to **4 public Ed25519 keys**, allowing zero-downtime key rotation without invalidating already-installed binaries. On Commercial Pro and Commercial SDK plans, developers generate and hold their own offline signing and recovery keys: the private half never touches Nexus servers, enabling emergency certificate issuance independently of Nexus infrastructure. See [Continuity & Recovery](../CONTINUITY.md).
