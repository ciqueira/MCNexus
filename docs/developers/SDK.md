# SDK (NexKeyRuntime)

[English](SDK.md) · [Português](../../pt-BR/docs/developers/SDK.md)

[Home](../../README.md) · [Developer Guide](../DEVELOPERS.md) · [SDK](SDK.md) · [Licensing](LICENSING.md) · [Commerce](COMMERCE.md) · [Releases](RELEASES.md) · [DCTL](DCTL.md) · [MIDI](MIDI.md)

## 1. Overview & OpenKey Integration

`NexKeyRuntime` (`ABI 1.0`, `1.x` series) is a native C/C++ client library backed by OpenKey for offline license verification, autonomous activation, release discovery, product notices, and hardware MIDI control. Public headers, JSON Schemas, examples, and precompiled binaries are published at [ciqueira/NexKeyRuntime](https://github.com/ciqueira/NexKeyRuntime).

- **`NexKeyRuntimeLicenseHandle`:** offline Ed25519 certificate verification, machine binding, background refresh, air-gap envelopes, and Render-Safe Archival.
- **`NexKeyRuntimeHandle`:** non-blocking update checks and localized plain-text product notices.
- **Built-in transport:** uses the OS native HTTPS stack (no `libcurl` or OpenSSL dependency).
- **Signed `ProductData`:** after tenant onboarding, Nexus issues a `tenant_id`, signing keyring, and a signed public `ProductData` blob (public keyring + gateway URL, no private secret; safe to commit to public repositories).

The SDK supports two integration modes on the same C ABI: **Plugin Mode** (`#2-plugin-mode`) and **Standalone Mode** (`#3-standalone-mode`).

## 2. Plugin Mode

Use Plugin Mode when shipping an OFX plugin or DCTL bundle paired with the MCNexus desktop application. MCNexus activates, downloads, updates, and rolls back in the background; the plugin only verifies the local receipt on disk.

```c
#include <nexkeyruntime/nexkeyruntime.h>

NexKeyRuntimeLicenseHandle *license = nexkeyruntime_license_create();
nexkeyruntime_license_set_product_data(license, PRODUCT_DATA);
nexkeyruntime_license_set_tenant_id(license, "your-tenant-id");
nexkeyruntime_license_set_variant(license, "download:default");
nexkeyruntime_license_load_local(license);

/* Hot path: single atomic memory read, zero locks, zero I/O, zero network. */
if (nexkeyruntime_license_render_decision(license) == NEXKEYRUNTIME_RENDER_ALLOW) {
    render_frame(frame);
}

/* Read edition (Demo/Trial/Full) off the render thread. */
NexKeyRuntimeLicenseSnapshot snapshot = { sizeof(snapshot) };
if (nexkeyruntime_license_get_snapshot(license, &snapshot) == NEXKEYRUNTIME_OK) {
    set_watermark_enabled(snapshot.edition_enum == NEXKEYRUNTIME_EDITION_DEMO);
}
```

## 3. Standalone Mode

Use Standalone Mode when integrating `NexKeyRuntime` into native desktop applications, CLI tools, headless render-farm nodes, or custom launchers with no MCNexus desktop app in the loop.

### Responsibility split

| Layer | Provided by NexKeyRuntime SDK + Nexus Backend | Owned by the Integrator |
|---|---|---|
| **Licensing core** | Stable C ABI (`1.0`), local Ed25519 verification, machine binding, `USER`/`SYSTEM` storage scopes | Calling the C API from your application lifecycle |
| **Network transport** | Built-in native OS HTTPS stack (no `libcurl` or OpenSSL dependency) | Running blocking calls on UI or worker threads |
| **Lifecycle & automation** | Background refresh, status callback, headless/render-farm detection, air-gap JSON envelopes | Activation, status, and error UI (GUI or CLI) |
| **Commerce & portal** | Direct Stripe checkout (0% platform commission), in-place `Demo`/`Trial` to `Full` upgrade, Customer Account Portal (`account.mcnexus.app`) | Pricing page, support routing, and product terms |
| **Releases & notices** | Cached metadata polling via `NexKeyRuntimeHandle` | Installer, packaging, binary download/update, and notice UI |
| **Continuity & tooling** | 4-slot Ed25519 keyring, offline recovery key, `nexkeyctl` CLI | Offline custody of the developer recovery private key |

### Autonomous C API lifecycle

Blocking network calls (`_activate`, `_deactivate`, `_request_sync`) must run on a UI or worker thread, never on a real-time render callback.

```c
#include <nexkeyruntime/nexkeyruntime.h>

static void on_license_status(NexKeyRuntimeLicenseStatus status, void *user_data) {
    /* Runs on an SDK background thread. Do not block or call back into the handle. */
    (void)user_data;
    record_status_change(status);
}

NexKeyRuntimeLicenseHandle *license = nexkeyruntime_license_create();
nexkeyruntime_license_set_product_data(license, PRODUCT_DATA);
nexkeyruntime_license_set_tenant_id(license, "your-tenant-id");
nexkeyruntime_license_set_variant(license, "download:default");
nexkeyruntime_license_set_scope(license, NEXKEYRUNTIME_SCOPE_USER);
nexkeyruntime_license_set_metadata(license, "product", "MyStandaloneApp");
nexkeyruntime_license_set_metadata(license, "appVersion", "1.0.0");
nexkeyruntime_license_set_callback(license, on_license_status, NULL);

nexkeyruntime_license_load_local(license);
nexkeyruntime_license_set_license_key(license, user_entered_key);
nexkeyruntime_license_activate(license);

/* Optional sync or self-service seat release. */
nexkeyruntime_license_request_sync(license, 0);
nexkeyruntime_license_deactivate(license);

nexkeyruntime_license_destroy(license);
```

Self-service deactivation (`nexkeyruntime_license_deactivate()`) enforces a default limit of 5 deactivations per license every 30 days. If a policy or server error occurs, the local receipt is preserved.

### Storage scope (`USER` vs. `SYSTEM`) and threading

- Call `nexkeyruntime_license_set_scope()` before `load_local()` or `activate()`:
  - `NEXKEYRUNTIME_SCOPE_USER` (default): receipt stored in the current user profile directory.
  - `NEXKEYRUNTIME_SCOPE_SYSTEM`: receipt stored in a machine-wide shared location for services, multi-user workstations, and render farms.
- `NexKeyRuntimeLicenseHandle` deduplicates background refresh across multiple instances in the same process and yields during active rendering. `NexKeyRuntimeHandle` (updates/notices) does not deduplicate: keep one singleton per process.
- `nexkeyruntime_license_destroy()` and `nexkeyruntime_destroy()` stop and join their background threads before returning.

### Headless processes, CLI, and air-gap envelopes

- **Headless override:** call `nexkeyruntime_license_set_headless(handle, 1)` on unattended render nodes or CLI workers to stay offline-only and prevent sync bursts across render farms. Pass `0` to force interactive sync when autodetection differs from your host.
- **Air-gap round trip (signed JSON envelopes, `.req` / `.resp`):**
  1. Export an activation request with `nexkeyruntime_license_export_activation_request(handle, path)` (derived machine binding, tenant, entitlement, optional key prefix; no secrets or raw hardware IDs; license key optional).
  2. Sign the request via the Account Portal, gateway, or developer offline recovery key.
  3. Import the certificate with `nexkeyruntime_license_publish_receipt(handle, cert_text)`.
  4. Release a seat offline with `nexkeyruntime_license_export_deactivation_proof(handle, path)`. Local receipts are cleared **before** the proof is written; this step is irreversible locally.
- **CLI utility:** `nexkeyctl` exposes the same activate, deactivate, status, and offline flows from the terminal.

### Commerce and Account Portal

Direct Stripe checkout (0% platform commission) supports one-time purchases, recurring subscriptions, and quantity-based multi-seat licensing with automatic `Demo`/`Trial` to `Full` upgrades on the same key. See [Commerce & Fulfillment](COMMERCE.md). End users on any plan (including Community and Commercial Start) can access [account.mcnexus.app](https://account.mcnexus.app) to inspect licenses and orders and release seats on inaccessible machines; air-gap responses are available on Commercial Pro and Commercial SDK plans.

## 4. Updates & Notices Handle

Both Plugin Mode and Standalone Mode can query releases and vendor notices via `NexKeyRuntimeHandle` (`nexkeyruntime_create()`, `nexkeyruntime_request_check()`, `nexkeyruntime_get_snapshot()`, `nexkeyruntime_get_active_notice()`).

- **URL restriction:** built-in actions (`open_update_action` / `open_notice_action`) require `deepLink` to begin with `mcnexus://updates/` or `mcnexus://notices/` and `notesURL` / `fallbackURL` to begin with `https://mcnexus.app/`. Standalone apps using their own installer or download pages must read `latest_version`, `release_id`, `notice.title`, and `notice.message` from the snapshots and open their own URLs instead (or supply a custom `fetch_manifest` callback).

## 5. Platforms, Build & Binary License

- **Available today:** macOS Universal (`arm64` + `x86_64`) and Windows (`x64`, `x86`, `arm64`). Linux and FFI bindings (Rust, Swift, Python, .NET) are on the [roadmap](../ROADMAP.md).
- **Windows static CRT requirement:** `nexkeyruntime.lib` is built with `/MT` (`MultiThreaded`). Linking with `/MD` (CMake default) fails with `LNK2038`. Set this before defining your target:

```cmake
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
```

- **Binary license (`BINARY_LICENSE.md`):** linking the compiled SDK binaries is free under the **Community** plan when your product is free to end users (including standalone apps). An active Commercial plan (`Start`, `Pro`, or `SDK`) is required when charging end users. Products linking the binary must include visible attribution to `NexKeyRuntime` (name and link to `https://github.com/ciqueira/NexKeyRuntime`) in an About/Credits screen or documentation. See [BINARY_LICENSE.md](https://github.com/ciqueira/NexKeyRuntime/blob/main/BINARY_LICENSE.md).

## 6. Local Sandbox Validation

Validate Plugin Mode, Standalone Mode, air-gap envelopes, and headless mode without installing DaVinci Resolve or the MCNexus desktop app:

- **Sandbox:** [NexKeyRuntime/sandbox](https://github.com/ciqueira/NexKeyRuntime/tree/main/sandbox)
- **Examples:** [01-minimal](https://github.com/ciqueira/NexKeyRuntime/tree/main/examples/01-minimal) · [02-activation](https://github.com/ciqueira/NexKeyRuntime/tree/main/examples/02-activation) · [05-offline](https://github.com/ciqueira/NexKeyRuntime/tree/main/examples/05-offline)

```bash
./build/bin/nexkeyctl --status --tenant=mcnexus-sandbox --product-file=sandbox/mcnexus-sandbox.nexkeydat
./build/bin/nexkeyctl --activate --key=2D3CD5-45AEE1-B61D54-86DB2C-7307CD-A7664D08 --tenant=mcnexus-sandbox --product-file=sandbox/mcnexus-sandbox.nexkeydat
```

When ready for tenant provisioning and `ProductData` issuance, send the intake form from the [Developer Guide](../DEVELOPERS.md) to [hello@mcnexus.app](mailto:hello@mcnexus.app).
