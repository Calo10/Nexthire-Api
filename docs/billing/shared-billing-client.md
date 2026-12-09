# Shared Nexa Billing client (`Nexa.Billing.Client`)

A product-agnostic .NET client for the Nexa Billing internal API.

* **Canonical source:** `Leadsphere-Api/libs/Nexa.Billing.Client` since 1.2.0 (Phase 6.1); Nexthire-Api holds an exact copy.
* **Version:** in `libs/Nexa.Billing.Client/VERSION` (currently `1.2.0` in every copy, aligned in Phase 7). 1.2.0 is additive over 1.1.0: typed credit grants, provider reserve / confirm / release, trial start, and the `provider_budget_exceeded` / `provider_pricing_missing` error codes.
* **No public package:** no public NuGet package and no extra repository.
* **Vendored copies:**
  * Each consuming service keeps an **exact copy** under its own `libs/Nexa.Billing.Client` with the same `VERSION`.
  * Copies: Nexthire-Api, Nexa-Document-Function, Leadsphere-Api, Leadsphere-Prospecting (all 1.2.0, identical source; target framework may differ).
  * Phase 7 check: hash the `.cs` files of each copy; any difference is a release blocker.

## Capabilities

* **Service authentication:**
  * Header `X-Nexa-Service-Key`, with one key per product.
  * Nexa rejects calls for another product (`403 product_not_allowed`).
* **Reads:**
  * entitlements and access (`GetEntitlementsAsync`, `CheckAsync`);
  * the public catalog;
  * the AI credit balance (`GetCreditsAsync`).
* **Capacity reports:** `ReportCapacityAsync`.
* **Unit usage:** `ReserveAsync`, `CommitAsync`, `ReleaseAsync` and `RecordUsageAsync`, all keyed.
* **AI usage:**
  * `ReserveAiAsync` (tokens + cost budget + pricing).
  * A 402 is returned as a failed result with reason `limit_exceeded`, `insufficient_balance` or `ai_budget_exceeded`.
  * A 422 returns `model_pricing_missing`; a 403 returns `feature_not_included`.
  * `RecordAiUsageAsync` takes provider-reported tokens; cached ≤ input is validated client-side.
* **Request plumbing:**
  * idempotency keys on every mutation;
  * correlation id propagation;
  * per-attempt timeout and retries with backoff on transport errors and 5xx;
  * cancellation tokens.
* **Typed errors:** `BillingServiceException` (status and error code) and `BillingDeniedException` / `BillingDenial` (customer-safe codes `BILLING_*`).
* **Telemetry:** `ActivitySource` and metrics (`BillingTelemetry`).
* **Targets:** `net8.0` and `net10.0`. It depends only on `Microsoft.Extensions.*` 8.x packages, so .NET 8 Functions can use it.

## Usage

* **Single-product services** (NextHire): `services.AddNexaBillingClient(configuration)` with the `NexaBilling` section (`BaseUrl`, `ServiceKey`, `Product`, `TimeoutSeconds`, `MaxRetries`, `CacheSeconds`).
* **Multi-product services** (Document Function):
  * Build one `NexaBillingClient` per product, from `NexaBilling:Products:{product}:ServiceKey`. See `BillingClientFactory`.
  * Unknown products fail closed.

## Updating the client

1. Change the canonical source in Nexthire-Api and bump `VERSION`.
2. Copy the folder byte-for-byte into each consumer and keep `VERSION` equal there:
   ```
   rsync -a --exclude bin --exclude obj <Nexthire-Api>/libs/Nexa.Billing.Client <consumer>/libs/
   ```
3. Build and test every consumer.
4. Stay additive: never change the meaning of an existing contract field. Nexa-Api's internal API is the source of truth (`docs/billing/api.md` in Nexa-Api).
