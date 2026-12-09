# Centralized AI, messaging and automation usage metering (Phase 4)

How every paid execution path across the Nexa services reserves, confirms and accounts usage in Nexa Billing.

* **Status:** implemented on `feature/nexa-billing-integration` in Nexthire-Api, Nexa-Messenger-Function and Nexa-Document-Function.
* **Rollout:** behind configuration; every mode defaults to `Disabled`, so merging changes no behaviour.
* **Related docs:**
  * `enforcement-coverage-matrix.md`: Phase 3 capacity and feature enforcement.
  * `nexa-billing-integration.md`: configuration and error contract.
  * `shared-billing-client.md`: the shared client and how other services vendor it.

## 1. Principles

* **One authority for usage.** Products meter; Nexa Billing owns the catalog, pricing, allowances, credits and the ledger.
* **No duplicated commercial configuration.** Products hardcode no allowances or prices; both are read from the catalog at call time.
* **Trusted organization and product only:**
  * The organization comes from the authenticated principal (`nexa_org_id`), the stored record (agents, workflows, schedules) or the routed tenant.
  * It never comes from a request body or a webhook payload.
  * Each service key belongs to exactly one product.
* **Reserve before paid work, then confirm actual usage:**
  * The reserved estimate only gates the call.
  * Ledger entries always come from provider-reported usage, never from the estimate.
* **Never double count:**
  * Every billing call carries a stable idempotency key derived from the operation (message id, execution id, analysis attempt).
  * Replays return the original result.
* **Never guess:**
  * When the provider outcome is unknown (timeout after the request was sent, missing usage), nothing is billed.
  * The record becomes `unresolved` and an operator decides.
* **Fail closed when enforcing:**
  * Missing pricing, an unknown product or model, or Nexa being unreachable blocks the paid call in `Enforced` mode.
  * In `ObserveOnly` mode these cases only produce local records.

## 2. Execution coverage matrix

**How to read the table:**
* **Reserve:** the reservation point. **Confirm:** the confirmation point. **Org / product:** how they are resolved.
* **Entitlement:** the gate checked before reserving, plus the metric charged.
* Every AI row charges `ai.tokens.monthly` and the internal cost budget `ai.budget.monthly`.
* **Status:** ✅ metered in Enforced mode.
* **Repositories:** NH = Nexthire-Api; MSG = Nexa-Messenger-Function; DOC = Nexa-Document-Function; WF = Nexa-Automation-Workflow; NEXA = Nexa-Api.
* **Tests** name a test class, or a test file followed by tests in it. AiMeteringTests, UnitMeteringTests, AgentBillingRestrictionTests, DocumentAnalysisBillingTests and MeteringIntegrationTests are NextHire test classes. MeteringTests (Document Function) contains the AiMeterTests and DocumentServiceBillingTests classes.

### 2.1 AI calls (Azure OpenAI)

All NextHire AI rows go through the `IMeteredChatClient` gateway, with these shared behaviours:
* **Retries:** none at provider level.
* **Reserve:** `ai/reserve`, keyed `nh:{record}:reserve`. **Confirm:** `ai/usage`, keyed `nh:{record}:usage`.
* **Provider 4xx/5xx:** the reservation is released.
* **Timeout:** the reservation is released and the record becomes `unresolved`.
* The grep check in §10 confirms that no direct `AzureOpenAIClient` remains outside `Billing/Metering`.

| Repo | Entry point | Model / deployment | Org / product | Entitlement | Behaviour beyond the shared lifecycle | Status | Tests |
|---|---|---|---|---|---|---|---|
| NH | WhatsApp bot reply (`WhatsAppInboundService` → `WhatsAppAiService`) | gpt-4o-mini / `whatsapp-bot` | Org = Nexa org of the resolved tenant GUID (never the webhook body). Product = `nexthire` | `ai.enabled` + `sourcing.whatsapp.enabled` | Output capped at 400 tokens. On denial no reply is sent; the inbound message is kept | ✅ | AiMeteringTests |
| NH | AI agents chat and runs (Aria, Vera, Kai, Lena, Mira; `AiAgentService.CompleteChatJsonAsync`) | gpt-4o-mini / `whatsapp-bot` | Org = hired-agent org (manual: token org) | `ai.agents.enabled` | Scheduled denial: stop, keep data, `BillingRestrictedAt` set on the agent, next run pushed one cadence period (15 min for an outage) | ✅ | AiMeteringTests, AgentBillingRestrictionTests |
| NH | Lead fit scoring (`SourcingLeadFitScoringAgent`) | gpt-4o-mini | Org = lead org | `ai.candidate_scoring.enabled` | On denial the lead is kept unscored | ✅ | AiMeteringTests |
| NH | Meta ad image prompt (`MetaAdsService.BuildDallePromptFromJobAsync`) | gpt-4o-mini | Org = token or agent org | `ai.enabled` | — | ✅ | AiMeteringTests |
| NH | Meta ad image generation (`CallAzureImageGenerationsAsync`) | `ads-image-generator` (image model) | Same as above | `ai.enabled` | Estimated output taken from `BillingMetering:ImageOutputTokensEstimate`. No image pricing exists in `ai_model_pricing`, so Nexa answers `model_pricing_missing` and **Enforced blocks the call** | ✅ (blocked until priced) | AiMeteringTests |
| NH | Workflow "Run AI" activity (`WorkflowAIService`) | Per request (mapped) | Org = workflow org | `ai.enabled` | Denial becomes the step failure `billing.{code}`; no infinite retry | ✅ | AiMeteringTests |
| DOC | `POST {product}/{org}/documents/{id}/analysis` (`AzureOpenAiAnalyzer`) | gpt-4.1-mini / `doc-analyzer` | Org and product from the function-key route; product mapped by `DocumentBilling:ProductMap` (unknown → blocked) | Nexa `ai/reserve` (no subscription → 402) | **Own lifecycle, not the NH gateway:** reserve keyed `docfn:{attempt}:reserve`, `max_tokens` = reserved output, confirm keyed `docfn:{attempt}:usage`. One attempt per claimed analysis; never invoked twice. Provider error releases; a timeout releases and is `unresolved`; a failed confirmation stays `pending_confirmation`, retried by the timer | ✅ | MeteringTests (DOC), RealMeteringIntegrationTests |
| NH | Resume analysis (`DocumentService.GetResumeAnalysisAsync`) | — (calls DOC) | — | — | **Not metered here** (DOC meters it). DOC's 402 is mapped to the standard billing denial | ✅ | DocumentAnalysisBillingTests |
| NH | Agent "run" token figures (`AriaSourcingPlaybook` estimates) | none | — | — | No provider call is made; these are UI estimates and are **not billed** | N/A | — |
| — | Streaming completions | — | — | — | No code path streams today. If streaming is added, it must go through `IMeteredChatClient.InvokeAsync` and report the final usage chunk | N/A | — |
| — | Azure AI Foundry agents / `AIProjectClient` | — | — | — | Not used in any repository (grep, §10) | N/A | — |
| Leadsphere-Prospecting | `leadsphere-discovery` | gpt-5-mini | — | — | **Out of scope (LeadSphere).** No gpt-5-mini pricing in the catalog; it must be priced before LeadSphere metering | ❌ not metered | — |

### 2.2 Messaging

Shared behaviour for every outbound row:
* **Reserve:** `usage/reservations`, made before submitting to the Messenger, keyed by the message id (`X-Message-Id`).
* **Confirm:** commit once the Messenger status says `sent` (provider accepted). The reconciler polls the Messenger status.
* **Duplicate submits:** the same message id is never enqueued twice.
* **Outcomes:**
  * a transport error or 5xx while submitting leaves the record `submitted` (uncertain);
  * a 4xx releases the reservation;
  * a Messenger `uncertain` status becomes `unresolved`.

| Repo | Entry point | Provider | Org | Metric | Status | Tests |
|---|---|---|---|---|---|---|
| NH → MSG | Org email (`EmailService.SendOrgEmailAsync`): HR report schedules, onboarding and offboarding notifications, agent outreach, workflow "send email", `POST /api/v1/email/send` (now `[Authorize]`; org from the token) | SendGrid | Explicit org of the record or token | `messaging.email.monthly`, **1 unit per recipient** | ✅ | UnitMeteringTests |
| NH | System email (magic link, password reset, invitations) | SendGrid | — | **Not metered by policy** (platform email, not customer usage) | N/A | — |
| NH → MSG | WhatsApp outbound (`NexaMessengerWhatsAppClient`): bot replies, inbox, interviews, workflows, templates | Twilio | Org = tenant GUID | `messaging.whatsapp.monthly`, **1 unit per message**; the provider id (SM…) is captured | ✅ | UnitMeteringTests |
| MSG | Inbound WhatsApp and email webhooks | Twilio / SendGrid | — | **Not counted** (inbound is free) | N/A | — |
| MSG | Service Bus send workers | SendGrid / Twilio | Tenant record | A timeout is marked `Uncertain` and never resent; a redelivery of an `Uncertain` message does not send | ✅ | UncertainOutcomeTests (MSG) |
| NEXA | Identity email (Nexa-Api `EmailService`, magic links) | SendGrid | — | Not metered by policy (platform email) | N/A | — |

### 2.3 Automation

| Repo | Entry point | Org | Metric | Reserve / confirm | Retry | Status | Tests |
|---|---|---|---|---|---|---|---|
| NH | `WorkflowTriggerService` (event triggers) | Workflow org | `automation.executions.monthly`, **1 per execution** | Reserve keyed by the execution id; confirm when the execution row is created; release on a duplicate or failure | Retries and resumes (`WorkflowDelayResumeHostedService`) never consume again | ✅ | UnitMeteringTests |
| NH | `POST workflow-executions` (manual) | Token org | Same | Same | Same | ✅ | UnitMeteringTests |
| WF | `Nexa.WorkflowAutomation` library (activities `RunAI`, `SendEmail`, `SendWhatsApp`) | Host-provided | Metered by the host providers above (AI and messaging separately from the execution) | — | — | ✅ via host | — |

**Nexa-Automation-Workflow:**
* It is a library vendored into NextHire as a DLL. Its activities call host interfaces (`IAIService`, `IEmailService`, `IWhatsAppService`), all implemented by the metered NextHire providers.
* It makes no provider call of its own, so it needed **no change and no canonical branch**.

## 3. Token accounting

* **Input** = the provider's `prompt_tokens` (Azure OpenAI), which already **include** cached tokens.
  * `CachedInputTokens` is reported separately (≤ input).
  * Nexa prices cached tokens at the cached rate and never adds them twice.
* **Output** = `completion_tokens`, which already **include** reasoning tokens.
  * `ReasoningTokens` is informational and is never added again.
* **Billable tokens** = input × input weight + output × output weight. The weights come from `ai_model_pricing`, currently 1/1.
* **Estimates exist only to reserve:**
  * **Input:** characters / `CharsPerTokenEstimate` (3.0), plus per-message overhead.
  * **Output:** the reserved output, which is also the `max_tokens` / `MaxOutputTokenCount` sent to the provider. The model can therefore never exceed the reservation.
* **Example,** verified in the real test: 120 input + 78 output tokens on gpt-4.1-mini = 198 billable tokens.
  * Cost: 120 × $0.40/M + 78 × $1.60/M = $0.0001728, exactly what Nexa recorded.

## 4. Pricing

* Pricing comes **only** from Nexa's `ai_model_pricing`. Products send provider, model and deployment, and Nexa resolves the price.
* **Deployment → model mapping** is configuration:
  * NextHire: `BillingMetering:Deployments`.
  * Document Function: `DocumentBilling:Deployments`.
* **Priced in dev (Central US deployments):**
  * `whatsapp-bot` → gpt-4o-mini: $0.15 input / $0.60 output / $0.075 cached per 1M tokens.
  * `doc-analyzer` → gpt-4.1-mini: $0.40 / $1.60 / $0.10.
* **Missing pricing:**
  * `leadsphere-discovery` (gpt-5-mini) and the image deployment `ads-image-generator`.
  * In `Enforced` mode Nexa answers `422 model_pricing_missing`, and the product blocks the call (`BILLING_FEATURE_UNAVAILABLE`).
  * **No price is invented.** Add it through the admin console (AI pricing) before enforcing these paths.
* **The AI reservation checks three things:**
  * the token allowance (plus purchased AI credits);
  * the internal monthly cost budget (`ai.budget.monthly`; missing = 0);
  * pricing.
* AI Boost credits extend tokens only, following the existing cost-budget policy.
* Budget exhaustion returns the same customer code as token exhaustion (`BILLING_AI_TOKENS_EXHAUSTED`), so internal budgets are never exposed.

## 5. Messaging and automation policies

* **Email:**
  * 1 unit per recipient (To + Cc + Bcc).
  * Reserved before submit and confirmed when the Messenger reports `sent`, meaning SendGrid accepted it.
  * Opens and deliveries are not billed separately.
* **WhatsApp:**
  * 1 unit per outbound message or template, reserved before submit and confirmed on provider acceptance.
  * The Twilio message id is captured.
  * Inbound messages are free.
  * **Twilio's per-message price is not modelled.** The allowance is a unit count, and no Twilio price is invented in Nexa.
* **Workflow executions:**
  * 1 unit per execution id.
  * Retries, resumes after delays and replays of the same execution consume nothing.
  * AI and messaging inside a workflow are metered separately by their own meters.
* **Allowances come from the catalog** and are never hardcoded. Dev reference values:
  * AI tokens: 5M / 25M / 75M.
  * Email: 2,000 / 10,000 / 30,000.
  * WhatsApp: 500 / 2,500 / 7,500.
  * Executions: 0 / 5,000 / 25,000.
  * An allowance of 0 (executions on Starter) behaves like an exhausted allowance (`BILLING_USAGE_LIMIT_EXCEEDED`, upgrade-eligible).
* **Periods:**
  * Allowances reset monthly from the subscription anchor, annual subscriptions included.
  * There is no limit on the number of agents: every agent path shares one organization AI pool.

## 6. Lifecycle and statuses

```
resolve org + product → access + feature gate → pricing key → estimate → reserve (Nexa) → invoke (output ≤ reservation)
   → confirm actual usage (Nexa releases the unused estimate) → done
   ├─ provider rejected (4xx/5xx)       → release
   ├─ timeout / no usage reported       → release + unresolved (never estimated)
   ├─ confirmation failed               → pending_confirmation (durable; reconciler retries with the same key)
   └─ release failed                    → pending_release (durable; the reconciler retries; Nexa also expires reservations)
```

**Statuses** (NextHire `nh_billing_usage` and Document Function `BillingUsageRecords`):
* in flight: `reserving`, `reserved`, `invoking`, `submitted`;
* awaiting settlement: `pending_confirmation`, `pending_release`;
* final: `confirmed`, `released`, `blocked`, `observed`, `unresolved`.

**Consumed usage is always recorded,** even when the business operation fails afterwards. Examples:
* The analysis JSON could not be stored.
* The WhatsApp reply was generated but the send was denied.

## 7. Retries and idempotency

| Layer | Behaviour |
|---|---|
| Shared client | Retries transport errors and 5xx with backoff on keyed calls only. Keys are stable, so a retry is a replay |
| Reservation key | `nh:{record}:reserve` / `docfn:{attempt}:reserve`. The record is created once per operation key (`{kind}:{operation}`, unique index) |
| Confirmation key | `…:usage`. If Nexa already released an expired reservation (409), usage is recorded directly with `…:usage-direct` |
| Messages | `X-Message-Id` makes the Messenger submit idempotent. A transport error after submit never resends: the reconciler reads the status instead |
| Messenger workers | Timeouts are marked `Uncertain` and completed without a Service Bus retry |
| Workflows | The execution id is the key; the trigger and manual paths use the same meter |
| Agents | A denial stops the run; the next scheduled attempt waits one cadence period (15 min for an outage) |
| Reconciler | Exponential backoff (15 s × 2ⁿ, ≤ 1 h). After `MaxReconcileAttempts` (30) → `unresolved`. Never an infinite loop |

## 8. Reconciliation and operator inspection

* **NextHire:** `UsageReconcilerHostedService` (every 30 s, leased with `UPDLOCK/READPAST`, so multiple instances are safe) handles:
  * `pending_confirmation` and `pending_release`;
  * `submitted` messages: polls the Messenger status and confirms, releases or marks `unresolved`;
  * stale in-flight records (over 15 min) after a crash: releases them.
* **Operator endpoints** (header `X-NextHire-Operator-Key`, hash in `BillingEnforcement:OperatorKeySha256`):
  * `GET /api/internal/billing/metering/records?orgId=&status=&max=`;
  * `POST /api/internal/billing/metering/records/{id}/replay`: re-runs confirmation or release for an `unresolved` record, with the same keys, so it is safe;
  * `POST /api/internal/billing/metering/reconcile`.
* **Document Function:** the `BillingReconcile` timer (every minute, Enforced mode only) retries pending confirmations and releases from the `BillingUsageRecords` table.
* **Nexa admin console (Nexa-Web):**
  * AI usage (`/ai/usage`, `/ai/usage/events`) and organization usage (consumption allowances used and reserved) show the real metered data.
  * This was verified on 2026-12-05 with real events: calls, model, deployment, agent, operation, tokens and cost.
  * Product-local `unresolved` records are visible only through the product operator endpoints (see §12).

## 9. Modes and configuration

| Mode | Behaviour |
|---|---|
| `Disabled` (default) | Previous behaviour; no billing calls |
| `ObserveOnly` | Calls proceed. Usage is recorded **locally only** (`observed`); nothing is reserved or deducted in Nexa, so nothing is counted twice when switching to Enforced |
| `Enforced` | Full lifecycle; denials block the paid call |

There is no request-level override: the mode is server configuration only.

**NextHire:**
* `BillingEnforcement:Mode`, plus per-feature overrides `BillingEnforcement:Features:{featureKey}` (for example `ai.tokens.monthly`).
* `BillingMetering:*` (section in `appsettings.json`): `AiProvider`, `Deployments`, `DefaultMaxOutputTokens`, `MaxOutputTokensCap`, `CharsPerTokenEstimate`, `ImageOutputTokensEstimate`, the reservation TTLs, `ReconcileIntervalSeconds`, `MaxReconcileAttempts`, `StaleInFlightMinutes`, `MessageAcceptanceTimeoutHours`.
* `BackgroundWorkers:Enabled` (default true) turns off the hosted services for local runs.
* `Webhooks:InboundKeySha256` is the SHA-256 of the key the Messenger sends as `X-Nexa-Webhook-Key`. When empty, the key is not required and a warning is logged.

**Messenger:**
* `Webhooks:ForwardKey`: a secret, from app settings or Key Vault.
* `X-Message-Id` needs no configuration.

**Document Function:**
* `DocumentBilling:Mode`, `DocumentBilling:ProductMap:{Route}` (default `NextHire` → `nexthire`) and `DocumentBilling:Deployments:{deployment}` (default `doc-analyzer` → `gpt-4.1-mini`).
* `DocumentBilling:UsageTableName`.
* `NexaBilling:BaseUrl` and `NexaBilling:Products:{product}:ServiceKey`. The key is a secret, and each product has its own key.

**Service auth:**
* Each calling service uses a Nexa service client: `ServiceAuth:Clients` in Nexa-Api, with scope `billing.internal` and its own product.
* The Document Function needs a key for `nexthire`. It can share NextHire's client or get its own (recommended, for audit).

## 10. Verification performed (2026-12-05)

**Mocked (in-memory ledger and provider):**
* NextHire: 465 tests in total, including the metering unit tests, acceptance scenarios, agent restriction tests and the Documents 402 mapping.
* Messenger: 25 tests.
* Document Function: 16 tests.

**Real** (Nexa-Api dev against NexaCoreDB-dev; marked test organizations, cleaned afterwards):
* **NextHire chain:**
  * a real gpt-4o-mini call: reserve → confirm, 21 billable tokens priced at $0.00000405;
  * the `nh_billing_usage` table in NexthireDB-dev;
  * email units: 2 recipients counted once despite a duplicate delivery;
  * an organization without a subscription is denied (`BILLING_SUBSCRIPTION_REQUIRED`);
  * missing pricing is blocked;
  * executions at 0 are blocked.
* **Document Function chain:** a real doc-analyzer gpt-4.1-mini call, 198 billable tokens priced at $0.0001728.
* The admin console API showed the events with model, deployment, agent, operation and cost.
* **No real customer messages were sent;** messaging was verified with mocked Messenger responses.

**Coverage grep:**
* No direct `AzureOpenAIClient` / `ChatClient` / `chat/completions` / `images/generations` call remains outside the metering gateway.
* No Foundry (`AIProjectClient`) usage exists anywhere.

## 11. Rollout

1. Configure the service keys (NextHire; Documents for `nexthire`), the deployment maps and the inbound webhook key, in every environment.
2. Price `ads-image-generator` (or accept that ad image generation stays blocked) before Enforced.
3. Turn on `ObserveOnly` in dev and QA, then compare local `observed` records with expectations for a few days.
4. Switch `Enforced` per feature (`BillingEnforcement:Features:ai.tokens.monthly`, then messaging, then executions), and set `DocumentBilling:Mode = Enforced`.
5. Watch `unresolved` and `pending_*` counts through the operator endpoint and the Nexa console's approaching-limits list.
6. **Rollback:** set the modes back to `Disabled`. Records stay; nothing is deleted.

## 12. Troubleshooting

| Symptom | Likely cause |
|---|---|
| `BILLING_FEATURE_UNAVAILABLE` on AI | Deployment not mapped or not priced (`model_pricing_missing`) |
| `BILLING_AI_TOKENS_EXHAUSTED` with tokens left | The internal cost budget is exhausted (`ai.budget.monthly`). Check the console's AI profitability page |
| `BILLING_SERVICE_UNAVAILABLE` | Nexa unreachable or the service key is wrong (401). Enforced fails closed |
| Messages stuck `submitted` | Messenger status unreachable. After 24 h they become `unresolved`; check the Messenger status endpoint |
| `unresolved` + `provider_usage_missing` | The provider returned no usage (for example image API versions without usage). Nothing was billed: decide manually |
| Document analysis `billing_restricted` | Allowance exhausted or plan. The document is intact; retry after renewal, upgrade or credits |
| Scheduled agent not running | `BillingRestrictedAt` is set in its context; the next run waits one cadence period |

## 13. Known limitations

* **Not metered:** LeadSphere (`leadsphere-discovery`, gpt-5-mini) is out of scope and unpriced.
* **Ad image generation** is blocked in Enforced mode until image pricing exists in `ai_model_pricing`. If the image API returns no `usage`, calls end `unresolved` (never estimated).
* **Twilio per-message cost** is not modelled; the WhatsApp allowance counts units.
* **Product-local `unresolved` records** are not yet shown in the Nexa admin console; use the product operator endpoints.
* **The inbound webhook shared key** is optional until `Webhooks:InboundKeySha256` (NextHire) and `Webhooks:ForwardKey` (Messenger) are configured. Configure both before Enforced: the inbound endpoints were anonymous before Phase 4.
* **Lead scoring** inside an Aria run catches its own denial per lead (the lead is kept). The run is still bounded by `MaxProcessed`.
* **Rollout status** of the newly metered features stays `planned` in the catalog until the product owner publishes them. Rollout status only affects catalog advertising, not metering.

## 14. Test and acceptance mapping

M = mocked ledger and provider. R = real chain against Nexa-Api dev (opt-in `NEXA_BILLING_IT_*`, `NEXTHIRE_IT_*` and `DOCFN_IT_*` variables). All real runs used marked test organizations, which were cleaned up afterwards.

| Requirement | Test(s) | Kind |
|---|---|---|
| AI reservation and confirmation; actual usage below the reservation | `AiMeteringTests.Reserve_invoke_confirm_actual_and_release_unused`; `MeteringIntegrationTests.Ai_call_is_reserved_priced_confirmed_and_visible_in_nexa`; DOC `Real_document_analysis_is_reserved_priced_and_confirmed_in_nexa` | M + R |
| Cached and reasoning token accounting | `Cached_tokens_are_reported_inside_input_and_not_counted_twice`, `Reasoning_tokens_are_informational_and_not_added_to_output_again`; DOC `Enforced_reserves_caps_output_and_confirms_provider_usage_once` | M |
| Missing model pricing | `Missing_pricing_blocks_the_paid_call_in_enforced_mode`; `MeteringIntegrationTests.Missing_pricing_blocks_before_the_provider_in_enforced_mode`; DOC `Denied_reservation_never_invokes_the_provider` | M + R |
| Exhausted allowance or internal budget | `Exhausted_allowance_without_credits_blocks_before_the_provider_is_called`, `Exhausted_internal_budget_blocks_with_the_customer_safe_code_only` | M |
| Purchased AI credits | `Purchased_credits_cover_usage_beyond_the_included_allowance` | M |
| Concurrent agent executions | `Concurrent_calls_cannot_overspend_the_allowance`, `AcceptanceScenarioTests.B_…` | M |
| Provider failure after partial consumption; streaming interruption (no streaming path; the same rule applies) | `Timeout_after_sending_is_kept_unresolved_and_never_estimated_into_usage`, `Provider_without_usage_report_is_kept_unresolved_not_guessed`, `Provider_error_releases_the_reservation_and_records_no_usage`; DOC equivalents | M |
| Billing confirmation failure | `Confirmation_failure_keeps_the_result_and_is_confirmed_later_exactly_once`, `Confirmation_outage_is_retried_by_the_reconciler_without_double_counting`; DOC `Failed_confirmation_is_durable_and_the_reconciler_confirms_it_exactly_once` | M |
| Service restart and reconciliation | `Restart_reconciliation_resolves_calls_interrupted_during_the_provider_call`, `Unit_never_submitted_after_a_crash_is_released`, `Operator_replay_of_an_unresolved_ai_record_confirms_once` | M |
| Email recipient counting | `Email_reserves_one_unit_per_recipient_and_confirms_on_provider_acceptance`; `MeteringIntegrationTests.Email_unit_is_reserved_and_confirmed_once_in_nexa` | M + R |
| WhatsApp provider acceptance | `Whatsapp_is_reserved_before_submit_and_confirmed_on_acceptance_with_provider_id` | M |
| Duplicate Service Bus deliveries | `Duplicate_delivery_of_the_same_logical_unit_consumes_once`; MSG `Already_Sent_Is_NoOp`, `Email_timeout_is_marked_uncertain_and_never_resent` | M |
| Uncertain provider submission | `Uncertain_submission_is_never_resent_and_becomes_unresolved_after_the_window`, `Messenger_reporting_an_uncertain_provider_outcome_becomes_unresolved_immediately`; MSG `UncertainOutcomeTests` | M |
| Workflow retries | `Workflow_execution_counts_once_per_execution_id_including_retries`, `AcceptanceScenarioTests.E_…` | M |
| Monthly renewal | `A_unit_blocked_by_an_exhausted_allowance_can_run_after_renewal`; DOC `Exhausted_allowance_persists_billing_restricted_keeps_the_document_and_can_retry_after_renewal` | M |
| Annual subscription with monthly allowances | Nexa-Api `UsagePeriodTests` (`UsagePeriodCalculator.MonthlyPeriodContaining`; the period is resolved in Nexa, not in products) | M |
| Cross-tenant isolation | `Metering_keys_cannot_cross_organizations`; `A_trusted_organization_is_required_and_gates_are_checked` | M |
| Cross-product isolation | `NexaBillingIntegrationTests.NextHire_key_cannot_read_another_products_billing`; DOC `Unknown_deployment_or_product_fails_closed_before_reserving` | R + M |
| Disabled, ObserveOnly and Enforced modes | `Disabled_calls_the_provider_without_any_billing_or_records`, `Observe_only_records_locally_and_never_touches_nexa`, `Observe_only_units_are_recorded_locally_without_reservations`, `Per_feature_mode_override_applies_to_ai_tokens`; DOC equivalents | M |
| Billing service outages | `Billing_outage_fails_closed_in_enforced_mode`, `Billing_outage_fails_closed_for_units_in_enforced_mode`; DOC `Nexa_outage_in_enforced_mode_fails_closed` | M |
| Customer usage status (70/90/100 %) | `Usage_status_thresholds`, `Usage_status_unlimited`, `BillingEndpointsTests` | M |

**Acceptance scenarios:**

* **A. Starter organization exhausts its AI allowance.**
  * Tests: `AcceptanceScenarioTests.A_…`, `Exhausted_allowance_without_credits_…`; DOC `Exhausted_allowance_persists_billing_restricted_…`.
  * ATS operations (jobs, candidates, pipeline) are not metered and are not affected by AI exhaustion.
* **B. Professional organization runs several agents.** Test: `AcceptanceScenarioTests.B_…`, which shows one pool shared by Aria, Vera, Kai, Lena and Mira, with attribution per agent.
* **C. AI Boost.** Tests: `Purchased_credits_cover_usage_beyond_the_included_allowance`, plus Nexa-Api credit tests. Credits extend tokens only; the internal cost budget still applies.
* **D. Email or WhatsApp allowance reached.**
  * Test: `Email_allowance_exhausted_blocks_before_submission`.
  * Nothing is sent and the record is `blocked`. Stored conversations and inbound messages are untouched.
* **E. Workflow with AI and messaging.** Test: `AcceptanceScenarioTests.E_…`. Each metric is counted once, and a retried execution id consumes no extra execution unit.
* **F. Provider accepted the operation, but Nexa was unavailable.**
  * Tests: `Confirmation_failure_keeps_the_result_and_is_confirmed_later_exactly_once`, `Confirmation_outage_is_retried_by_the_reconciler_without_double_counting`; DOC `Failed_confirmation_is_durable_and_the_reconciler_confirms_it_exactly_once`.
  * The durable record is confirmed later with the same idempotency key.
