# NextHire customer Subscription & Billing (Phase 5)

Settings → **Subscription & Billing** in Nexthire-Web (`/app/settings/billing/*`) is backed by the `api/billing/*` customer endpoints in this repository. NextHire is a thin, authenticated proxy: **every price, limit, proration, invoice amount and credit balance comes from Nexa-Api**. The browser never receives Nexa service keys or Stripe secrets, and never computes an authoritative amount.

## Architecture

```
Nexthire-Web ──(NextHire JWT)──► Nexthire-Api  api/billing/*  ──(the user's own Nexa JWT)──► Nexa-Api  v1/billing/org/*  ──► Stripe
```

* The Nexa user token comes from `NexaAccessTokenResolver` (header `X-Nexa-Access-Token`, then the token store, then a refresh).
* The token's `org_id` claim must match the caller's NextHire organization. A mismatch returns `403 BILLING_REAUTH_REQUIRED`. The browser's org id is never trusted. A 401 is never returned, because the web app treats 401 as a logout.
* Financial operations, invoices and the agreement require an **organization billing administrator**: the Nexa membership role `owner` or `admin`. This is checked through `ListOrgMembersAsync` **before** anything reaches Nexa. Nexa enforces the same rule again with `BillingManager`. Recruiters and hiring managers get a read-only view: plan, usage and AI balance.

## Endpoints (`Controllers/BillingAccountController.cs`)

| Method | Path | Who | Notes |
|---|---|---|---|
| GET | `account` | member | `{permission, canManageBilling, enforcement, subscriptionState, subscription}`. `permission` is one of granted, denied, unavailable or reauth_required |
| GET | `ai-credits` | member | Included pool, purchased credits, `budgetBlocked` (shown as "contact support"), grants, breakdown by agent and operation from `nh_billing_usage`. **No costs** |
| GET | `invoices?status&page&pageSize` | admin | Nexa invoices for `nexthire`. `outstandingMinor` applies only to open or uncollectible invoices, so unpaid is never counted as collected |
| GET | `agreement` | admin | Customer-safe whitelist of the negotiated agreement: items, discounts, promotion, transitions, negotiated entitlements |
| POST | `subscription/change/preview` | admin | Server preview: proration lines, `amountDueNowMinor`, `effectiveAt` (`immediately_after_payment` or `period_end`) |
| POST | `subscription/change` | admin | Requires an `Idempotency-Key` (`^[A-Za-z0-9_:-]{8,100}$`) |
| DELETE | `subscription/pending-change` | admin | Cancels a scheduled downgrade |
| POST | `subscription/cancel`, `subscription/reactivate` | admin | Cancel at period end, then keep |
| GET | `addons` · POST `subscription/addons/{code}/preview` · PUT `subscription/addons/{code}` | member · admin · admin | Only add-ons published for the plan. PUT takes a quantity from 0 to 100 and an `Idempotency-Key` |
| POST | `checkout/subscription`, `checkout/addon` | admin | Stripe Checkout. Return URLs are built **server-side** from `Frontend:BaseUrl`. The response must be an https URL |
| POST | `portal` | admin | Stripe portal session. Nexa fails closed without `Billing:Stripe:PortalConfigurationId` |

Errors use `{message, error:{code, reason, message}, correlationId}`. Phase 5 codes:
* `BILLING_ADMIN_REQUIRED`
* `BILLING_REAUTH_REQUIRED`
* `BILLING_NOT_FOUND`
* `BILLING_CONFLICT`
* `BILLING_INVALID_REQUEST`
* plus the Phase 3 `BILLING_*` codes.

Nexa status codes are mapped as follows:

| Nexa status | NextHire result |
|---|---|
| 401 | 403 REAUTH |
| 403 `billing_role_required` | ADMIN_REQUIRED |
| 402 | SUBSCRIPTION_REQUIRED |
| 404 | NOT_FOUND |
| 409 | CONFLICT |
| 400 / 422 | INVALID_REQUEST |
| any other | 503 SERVICE_UNAVAILABLE |

## Payment return flow

Stripe redirects to `/app/settings/billing/return?flow=subscription|addon|portal&result=success|canceled`. **The redirect itself grants nothing.** The page polls the authoritative state through `account` and `ai-credits`:
* subscription: active or trialing;
* AI Boost: a new grant beyond the baseline stored before the redirect.

It shows "confirmed" only after the Stripe webhook has been processed by Nexa. Otherwise it shows "pending" with a safe re-check, and no second charge is possible.

## Configuration

| Setting | Repository | Purpose |
|---|---|---|
| `Frontend:BaseUrl` | Nexthire-Api | Origin for Checkout and portal return URLs |
| `Nexa:BaseUrl` | Nexthire-Api | Nexa-Api base (the named `Nexa` HttpClient) |
| `Billing:AllowedRedirectOrigins` | Nexa-Api | Must include the NextHire web origin |
| `Billing:Stripe:PortalConfigurationId` | Nexa-Api | **Required.** A restricted portal configuration: payment methods, billing details, invoices, cancellation; **no plan switching** |
| `BillingEnforcement:Mode` | Nexthire-Api | The UI says "limits are monitored but not enforced" in `ObserveOnly` and "limits are not applied" in `Disabled`. It never claims enforcement it does not have |

## Verification (2026-12-05, Stripe test mode, marked test orgs)

The run used the NextHire web on `localhost:5173`, Nexthire-Api in `ObserveOnly`, and Nexa-Api dev on NexaCoreDB-dev. Webhooks were delivered with valid signatures. Results:

* Starter Checkout with test card 4242: the return page stayed "pending" until the webhook, then showed confirmed.
* Upgrade to Professional:
  * the preview showed $250.00 of proration due now;
  * a double click produced exactly one `subscription.upgraded` event and one Stripe invoice.
* Downgrade:
  * the preview showed $0 due, effective at period end, and listed the reduced features;
  * the change was scheduled, then cancelled.
* AI Boost S ($19): no credits after the redirect; 5,000,000 credits after the webhook.
* Invoices: 3 paid, with an outstanding amount of $0.
* Portal: payment method, invoices and cancellation only (no plan change).
* Cancel at period end, then reactivate.
* Recruiter: read-only. No plan or purchase buttons; invoices are refused with `BILLING_ADMIN_REQUIRED`.
* Enterprise agreement:
  * $1,500 base + $500 user, $500 off for 4 cycles;
  * shows "$1,500 until Apr 5, 2027 (4 cycles left), then $2,000".
* Spanish and English, at 390 px (no horizontal overflow) and desktop widths.

All test records (orgs, users, Stripe test customers, the agreement's private product and coupon) were removed after the run.
