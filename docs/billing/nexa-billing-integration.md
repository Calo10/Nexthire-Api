# NextHire ↔ Nexa Billing integration (Phase 3)

Nexa Billing (Nexa-Api, NexaCoreDB) is the **single authority** for subscriptions, entitlements, limits and access state.
NextHire enforces those decisions server-side. NextHire never calls Stripe and keeps no copy of plans, prices or limits.

Coverage of every mutation path: [`enforcement-coverage-matrix.md`](enforcement-coverage-matrix.md).

## 1. Architecture

```
NextHire API (controllers / services / hosted services)
  └─ Billing enforcement layer      nexthire_api.Billing   (IBillingGuard, capacity lock, counters, rollout mode, error contract)
      └─ Nexa Billing client        libs/Nexa.Billing.Client (product-agnostic: IBillingClient, IEntitlementService,
          │                                                   ISubscriptionAccessService, ICapacityService, IUsageReservationService,
          │                                                   IBillingContext, IBillingCache)
          └─ Nexa-Api internal API   v1/internal/billing/orgs/{org}/products/nexthire/…   (X-Nexa-Service-Key, product-scoped)
              └─ NexaCoreDB
```

- `libs/Nexa.Billing.Client` references no NextHire code. It can move to a shared package later, but that needs explicit authorization
  (no separate repository or NuGet now). LeadSphere or other products can reuse it with their own `Product`.
- The client sends a correlation id on every call (`X-Correlation-Id`, taken from the incoming request), plus the service key.
  Mutations also carry an `Idempotency-Key`. Every call supports cancellation and has a per-attempt timeout. Errors are typed (`BillingServiceException`).
- Retries: reads, absolute capacity snapshots (PUT) and keyed mutations (reservations, usage events) are retried on transient errors
  (5xx, 408, 429, timeouts, network), with backoff. Commit and release take no idempotency key in Nexa-Api, so they are **never retried**.
  An unconfirmed reservation expires (TTL) on the Nexa side.

## 2. Organization and product mapping

- The NextHire JWT `org_id` claim **is** the NexaCore organization id (`JwtTokenService` sets `org_id` = `nexa_org_id`).
  Enforcement always takes it from the validated token (`ClaimUtils.RequireOrgId`). Background jobs take it from the owning record (for example `org_ai_agents.org_id`).
  No endpoint accepts an organization id from the request body or query for billing.
- The product is configuration (`NexaBilling:Product = nexthire`). Nexa-Api restricts the service key to that product
  (`ServiceAuth:Clients[].Products = ["nexthire"]`): with the NextHire key, a call for `leadsphere` returns `403 product_not_allowed`.
  This is verified by the integration tests.
- Cache keys combine product **and** organization, and a snapshot whose `organizationId` differs from the requested one is rejected (`tenant_mismatch`).

## 3. Configuration

| Setting | Default | Notes |
|---|---|---|
| `NexaBilling:BaseUrl` | `http://localhost:5278/` | Nexa-Api |
| `NexaBilling:ServiceKey` | empty | **Secret**: Key Vault / App Service setting / `appsettings.Development.local.json` (git-ignored). Never in source control, never sent to the frontend |
| `NexaBilling:Product` | `nexthire` | |
| `NexaBilling:TimeoutSeconds` / `MaxRetries` / `CacheSeconds` | 5 / 2 / 60 | |
| `BillingEnforcement:Mode` | `Disabled` | `Disabled` / `ObserveOnly` / `Enforced` |
| `BillingEnforcement:Features:{key}` | — | Per-feature mode for gradual rollout |
| `BillingEnforcement:BlockPaidOperationsWhenRestricted` | `true` | Read-only policy (§6) |
| `BillingEnforcement:CountPendingInvitesAsSeats` | `true` | Seat policy |
| `BillingEnforcement:CapacityLockTimeoutSeconds` | 15 | |
| `BillingEnforcement:ManageSubscriptionUrl` | empty | Link returned with upgrade options |
| `BillingEnforcement:OperatorKeySha256` | empty | Enables the product-level reconciliation endpoint (hash only) |

On the Nexa-Api side, issue the key (store only its hash):

```
KEY=$(openssl rand -hex 32)          # give KEY to NextHire as NexaBilling:ServiceKey (secret store)
printf %s "$KEY" | shasum -a 256     # → ServiceAuth:Clients:N:KeySha256 in Nexa-Api
ServiceAuth:Clients:N:Id = nexthire
ServiceAuth:Clients:N:Scopes:0 = billing.internal
ServiceAuth:Clients:N:Products:0 = nexthire
```

## 4. Rollout (Disabled → ObserveOnly → Enforced)

| Mode | Behaviour |
|---|---|
| `Disabled` (default) | No billing calls at all. Legacy behaviour, so existing deployments are not affected by merging this code |
| `ObserveOnly` | Every decision is evaluated, logged (`Billing would deny …`) and counted (`nexa.billing.enforcement.decisions{outcome=observed}`), but nothing is blocked, including during outages. Use it to measure the impact before enforcing |
| `Enforced` | Denials block with the standard error. Nexa unreachable → **fail closed** for new paid resources |

- The mode comes from configuration only. No header, query string or body field can change it or bypass a check.
- Recommended sequence per environment: dev `Enforced` (tested) → QA `ObserveOnly` → QA `Enforced` → production `ObserveOnly` for at least one billing cycle,
  reviewing the observed denials and the reconciliation report → production `Enforced`, possibly per feature through `Features:{key}`.
  **Production is never switched automatically.**
- Rollback: set `Mode = Disabled` (no deploy needed). Removing the integration: delete the guard calls (each one is marked with
  `_billing.`), the `Billing/` folder, `libs/Nexa.Billing.Client` and the registrations in `Program.cs`. No NextHire table was added, so no data migration is needed.
- Legacy compatibility: the `account-status` suspension check (`NexaClient.GetOrganizationStatusAsync`) is unchanged and still applies.

## 5. Enforcement model

- **Boolean features**: entitlement snapshot (cache ≤ 60 s). The checks are: access level, feature present, rollout not `disabled`, `enabled`.
- **Capacity features**: `IBillingGuard.WithCapacityAsync(org, key, requested, action)`:
  1. acquire an exclusive lock for (org, key). `sp_getapplock` (session owner) in NexthireDB, so it works across API instances;
  2. count live in NextHire;
  3. ask Nexa for a **fresh** decision (`GET …/entitlements/{key}/check?quantity=&current=`). Cached snapshots never authorize capacity;
  4. run the local mutation (its own local transaction);
  5. release the lock and report the new absolute count to Nexa (`PUT …/capacity/{key}`, best effort; reconciliation repairs misses).

  With 9/10 active and two concurrent activations, exactly one succeeds (unit test, and integration test against Nexa-Api dev).
  `requested = 0` (drafts, edits, re-association of an existing candidate, reductions) never checks, so customers over capacity can always reduce.
- **Why no reservation for capacity**: Nexa-Api reservations exist only for consumption features (`not_consumption_feature`).
  For capacity, NextHire owns the count and the serialization. The sequence *check → local transaction → report* gives the guarantees of §17:
  no double consumption (the count is absolute), no leak (nothing to release), no unauthorized creation (lock + fresh check). It needs no distributed transaction.
  Consumption features use reserve → work → commit / release (§10).
- **Downgrades** never delete data. Over capacity: new creation is blocked, while edits, reads, exports and reductions keep working.
  `GET api/billing/usage` lists `overCapacity`.

## 6. Access state and the read-only policy

The access level comes from Nexa (`AccessPolicy`): `full`, `restricted` (past due after grace, unpaid, paused) or `none`
(no subscription, canceled, expired, awaiting payment, suspended).

**Gap:** Nexa defines no explicit read-only policy for products. NextHire implements a **conservative, configurable** one
(`BlockPaidOperationsWhenRestricted`, default `true`):
- `restricted`: data is preserved; every read, export and edit that does not consume capacity keeps working. Every gated paid operation
  (all ✅ rows of the matrix) is blocked with `BILLING_SUBSCRIPTION_INACTIVE`. Nexa-Api itself also denies `requested > 0` when the subscription is not active.
- `none`: gated operations are blocked with `BILLING_SUBSCRIPTION_REQUIRED`, `_INACTIVE` or `_SUSPENDED`. Administrative suspension of the
  whole account keeps using the existing `account-status` check.

## 7. Error contract

HTTP 402 (subscription, feature not included, capacity, usage), 403 (`SUSPENDED`, `FEATURE_UNAVAILABLE`), 503 (`SERVICE_UNAVAILABLE`):

```json
{
  "message": "Your plan limit for this resource has been reached.",
  "error": {
    "code": "BILLING_CAPACITY_EXCEEDED",
    "message": "Your plan limit for this resource has been reached.",
    "product": "nexthire",
    "featureKey": "jobs.active.max",
    "usage": 10, "limit": 10, "requested": 1, "remaining": 0,
    "upgradeEligible": true
  },
  "correlationId": "…"
}
```

Codes: `BILLING_SUBSCRIPTION_REQUIRED`, `BILLING_SUBSCRIPTION_INACTIVE`, `BILLING_SUBSCRIPTION_SUSPENDED`, `BILLING_FEATURE_NOT_INCLUDED`,
`BILLING_FEATURE_UNAVAILABLE`, `BILLING_CAPACITY_EXCEEDED`, `BILLING_USAGE_LIMIT_EXCEEDED`, `BILLING_AI_TOKENS_EXHAUSTED`, `BILLING_SERVICE_UNAVAILABLE`.
`message` stays at the top level because the existing frontend displays it. Internal Nexa reasons, provider costs, AI budgets, override sources,
credentials and other organizations' data are never returned. Unknown reasons map to `FEATURE_UNAVAILABLE` (fail closed).

## 8. Customer endpoints (no UI in this phase)

All endpoints are authenticated, and the organization comes from the token.

| Endpoint | Content |
|---|---|
| `GET api/billing/subscription` | plan (key, name, interval), status, access, current period, enforcement mode, manage URL |
| `GET api/billing/access` | level, reason, grace end, `readOnly`, `canCreatePaidResources` |
| `GET api/billing/entitlements` | customer-visible features only (`customerVisible` flag from Nexa), without sources |
| `GET api/billing/usage` | capacity (live NextHire counts where NextHire owns them), consumption for the period, `overCapacity` list |
| `GET api/billing/upgrade-options` | the public NextHire catalog from Nexa (`GET v1/billing/products/nexthire`) plus the current plan key. No second catalog |
| `POST api/billing/reconciliation?dryRun=true` | org-level reconciliation, NextHire `account_admin` only (§9) |

## 9. Reconciliation and migration of existing organizations

- `POST api/billing/reconciliation?dryRun=true|false` (org `account_admin`) and `POST api/internal/billing/reconciliation?dryRun=…`
  (product level, all orgs with NextHire data, header `X-NextHire-Operator-Key`; disabled unless `OperatorKeySha256` is set).
- Dry run (default): for each counted capacity it shows the live count, Nexa's snapshot, the limit, whether they differ and whether the org is over capacity.
- Apply: reports the live counts as absolute snapshots. It is idempotent: running it twice changes nothing. It never modifies NextHire data,
  never resets counters, never deletes anything and never assigns a subscription.
- Audit: structured `AUDIT billing.reconciliation` log event (actor, org, dryRun, differences, reported). No customer data is logged.
- **Migration path** for existing NextHire organizations:
  1. Deploy with `Mode = Disabled`.
  2. Run the product-level reconciliation as a dry run. It lists orgs with `access = none`: these have no NextHire subscription in Nexa, or only a legacy
     onboarding / Core HR plan (see Nexa-Api `docs/billing/legacy-migration.md`).
  3. The commercial owner decides per org (grandfather through a private plan, manual or pilot plan, or move to a public plan). Nothing is assigned automatically.
  4. Apply the reconciliation so Nexa has every snapshot, then `ObserveOnly`, then `Enforced` (§4).

## 10. Phase 4 preparation (consumption: not enforced yet)

`IUsageReservationService` (reserve with a stable idempotency key → work → commit with the **actual** quantity, or release; `RecordAsync` for
after-the-fact events) is ready for `ai.tokens.monthly`, `messaging.email.monthly`, `messaging.whatsapp.monthly` and `automation.executions.monthly`.
Phase 3 does **not** enforce or record them. No artificial token estimates are sent as authoritative usage. NextHire's local `TokenUsageRepository`
estimates remain internal analytics. The Nexa-Document, Nexa-Messenger and Nexa-Automation repositories were not modified.

## 11. Observability

Meter and ActivitySource `Nexa.Billing.Client`:
- `nexa.billing.client.duration{product,operation,outcome}`, `.failures`, `.retries`;
- `nexa.billing.cache.hits` / `.misses` / `.age` (staleness);
- `nexa.billing.enforcement.decisions{product,feature,outcome,code}` (allowed / denied / observed / unavailable);
- `nexa.billing.reservation.failures`, `nexa.billing.confirmation.failures{stage}`, `nexa.billing.capacity.reports`, `nexa.billing.reconciliation.diffs`.

Labels are low-cardinality: no organization ids, user data or candidate data. Logs carry the correlation id, which Nexa-Api also logs,
so a NextHire request can be followed into Nexa. The service key, request and response bodies and candidate PII are never logged.
The pre-existing candidate email in the create-conflict log line was removed.

## 12. Testing

- Unit (`tests/nexthire-api.Tests/Billing`, 59 tests):
  - client: scoping, headers, retries only when safe, keyed retries reuse the key, 402 handling, configuration;
  - cache: isolation per org and product, stampede protection (20 concurrent misses → 1 load), tenant mismatch;
  - guard: all three modes, per-feature override, the 9/10 race (and the same race without the lock, which over-allocates), 12 concurrent requests against 5 free slots,
    outage fail-closed / observe, lock timeout, restricted and none access mapping, rollout disabled, unknown feature, reductions over capacity, snapshot reporting;
  - error contract;
  - customer endpoints: visibility filtering, live usage and over-capacity, read-only access, outage 503, reconciliation dry run vs apply, admin-only.
- Integration against a running Nexa-Api dev (`NexaBillingIntegrationTests`, 8 tests, opt-in through `NEXA_BILLING_IT_*`). Run 2026-12-05 in Enforced mode
  with marked, temporary orgs (cleaned up afterwards):
  - entitlements read dynamically;
  - 9/10 race → exactly one success;
  - capacity snapshot persisted;
  - org without subscription → `BILLING_SUBSCRIPTION_REQUIRED`;
  - boolean gates follow the plan;
  - NextHire key refused for LeadSphere (403), invalid key refused (401);
  - capacity report on a boolean refused.
- Not run: a full HTTP run of NextHire against NexthireDB-dev. That database was not reachable from the development machine.
  `SalesAccessMiddleware` queries it on every authenticated request. The SQL counters and `sp_getapplock` therefore have no automated test against SQL Server yet
  (see the report). Run the smoke test in the dev environment before `ObserveOnly` in QA.
