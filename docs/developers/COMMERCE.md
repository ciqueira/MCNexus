# Commerce & Fulfillment

[English](COMMERCE.md) · [Português](../../pt-BR/docs/developers/COMMERCE.md)

[Home](../../README.md) · [Developer Guide](../DEVELOPERS.md) · [Licensing](LICENSING.md) · [Commerce](COMMERCE.md) · [Releases](RELEASES.md) · [DCTL](DCTL.md) · [MIDI](MIDI.md)

## 1. Architecture Overview (0% Commission Direct Stripe)

Nexus Commerce connects checkout directly to the developer's own **Stripe** account with **0% platform commission** (standard Stripe processing fees apply directly on the seller's account, and Nexus is not a Merchant of Record). An offer catalog links price, product, edition, variant entitlements, payment account, and the legal URLs displayed at checkout.

- **Today in production:** native Stripe (one-time purchases, recurring subscriptions, and quantity-based multi-seat licensing via Payment Links and verified webhooks).
- **On the roadmap:** standardized webhook adapters for Lemon Squeezy, Shopify, and Pix.

## 2. Buyer Identity (Email OTP, Google, GitHub)

Buyers and free-license users do not need a GitHub account to claim or purchase a plugin. In production, checkout and claim portals support:

- **Email OTP verification** (short-lived verification code with anti-abuse protection);
- **Google OAuth**;
- **GitHub OAuth**.

## 3. Single-Issue Fulfillment & Duplicate Protection

Upon payment confirmation, the webhook bridge records the order and payment event, tracks every fulfillment attempt per order, and deduplicates retried Stripe webhook deliveries so a single purchase never issues duplicate licenses. The issued key is shown on screen (one-time reveal) and delivered via transactional email.

## 4. In-Place Demo/Trial to Full Upgrade

When a customer evaluates a plugin using a `Demo` or `Trial` key and later purchases a `Full` license using the **same verified email address**, Nexus automatically promotes the existing license key to `Full`. On the next background sync, `NexKeyRuntime` updates `edition_enum` to `NEXKEYRUNTIME_EDITION_FULL` without reinstalling files or breaking existing timelines and projects.

## 5. Recurring Subscriptions (Stripe Lifecycle Sync)

Nexus synchronizes Stripe subscription events directly with the issued license key:

- **Active and past due:** while Stripe retries a failed payment (`past_due`), the license remains `Full` so work in progress is not interrupted unexpectedly.
- **Canceled, unpaid, or full-cycle refund:** when a subscription ends (`canceled`, `unpaid`) or receives a full refund for the current billing cycle, the license automatically downgrades to `Demo` while preserving its underlying license status. Partial refunds do not downgrade the key.
- **In-place resubscription:** if the same buyer resubscribes later, the existing key is promoted back to `Full` automatically without issuing a duplicate key or breaking saved projects.
- **Offline sync:** downgrades take effect on workstations on the next background sync or when the license's offline window expires.

## 6. Quantity-Based Multi-Seat Licensing

Offers can configure a fixed seat limit per key or derive the activation limit directly from the quantity purchased on Stripe, for both one-time purchases and recurring subscriptions. By default, each seat unlocks one workstation; an offer can also unlock more than one machine per seat (for example, 1 seat for 2 machines):

- **Seat increases:** adding seats in a subscription applies immediately to the license key.
- **Seat reductions:** reducing seats in the Stripe Customer Portal takes effect at the end of the current paid billing cycle. After the cycle turns, the buyer gets a short grace period to deactivate extra machines manually; if the key is still over the new limit afterwards, the machines unused for the longest time are released automatically.

## 7. Auditable Legal Acceptance & Division of Responsibilities

Every commercial order records the exact timestamp and version of the product's Terms, Privacy Policy, and Refund Policy accepted by the buyer. The developer remains the merchant of record on Stripe (handling VAT/sales tax configuration and product support), sets pricing and refund terms, and processes refunds in the Stripe Dashboard; Nexus operates the checkout bridge, license issuance, and credential delivery. Stripe refund (`charge.refunded`) and dispute (`charge.dispute.created`/`closed`) webhooks update licenses automatically: full refunds on one-time purchases or subscriptions downgrade the key to `Demo` (preserving the key for future in-place repurchase), and disputes sync license state across opening and resolution. See [Tenant Legal Guide](../TENANT_LEGAL_GUIDE.md).
