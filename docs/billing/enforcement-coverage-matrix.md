# NextHire billing enforcement coverage matrix (Phase 3)

Every API endpoint and background operation that **creates, activates, modifies, imports, restores or consumes** a commercially
restricted resource. The paths were audited in this repository (branch `feature/nexa-billing-integration`, from `develop` 245676b)
**before** any enforcement code was written, by reading the controllers, services, repositories and hosted services.

Keys are the short Nexa catalog keys (the `nexthire.` prefix is removed). Limits always come from Nexa Billing at runtime.

Legend:
- ✅ **enforced**: server-side check in NextHire, behind the rollout mode.
- 🔁 **released**: the operation reduces usage; the new count is reported to Nexa and nothing is checked (reductions are always allowed).
- ➖ **no consumption**: the path re-associates or updates an existing record, or creates something that does not count.
- ⛔ **not enforced (gap)**: the resource exists only partially or the key does not map cleanly. Each gap has a documented reason.

## 1. Capacity features

| Feature key | Count (NextHire DB) | Path | Endpoint / trigger | Enforcement point | Requested | Status |
|---|---|---|---|---|---|---|
| `users.recruiter.max` (seats) | `nh_users` rows of the org (members + pending invites, see §4) | Invite user | `POST api/org/users` | `OrgUserService.InviteAsync`, around the Nexa invite and the pending `nh_users` upsert | 1 (0 when re-inviting someone already pending) | ✅ |
| | | Re-invite pending user | same | same | 0 | ➖ |
| | | Remove pending invite | `DELETE api/org/users/{id}` | `OrgUserService.RemoveInvitedAsync` | — | 🔁 |
| | | Role change | `POST/DELETE api/users/{id}/roles`, `PATCH api/org/users/{id}` | none needed: every NextHire user already holds one seat whatever the role | 0 | ➖ |
| | | Invite acceptance / activation | Nexa-Api (`v1/orgs/{org}/invites`), synced on `GET api/org/users` | none: an accepted invite turns the pending row into a member, the same seat (no double count) | 0 | ➖ |
| | | Members added outside NextHire (Nexa org admin, another product) | `OrgUserService.ListAsync` sync | ⛔ not blocked: membership is shared by all Nexa products, and blocking it would change behaviour for unrelated products (§12). Shown as over-capacity; new invites blocked | — | ⛔ |
| | | Bulk invite | no such endpoint | — | — | n/a |
| `jobs.active.max` | `jobs` with status open/active (case-insensitive) | Create job | `POST api/jobs` | `JobService.CreateJobAsync` | 1 if status is Open/Active or omitted (default `Open`); 0 for drafts | ✅ |
| | | Publish / reopen / reactivate | `PUT api/jobs/{id}` with `status` | `JobService.UpdateJobAsync` | 1 only for an inactive → active transition | ✅ |
| | | Edit without status, close, fill | `PUT api/jobs/{id}` | same | 0 | ➖ / 🔁 |
| | | Delete job | `DELETE api/jobs/{id}` | `JobService.DeleteJobAsync` | — | 🔁 |
| | | Refresh date, ad design | `POST api/jobs/{id}/refresh`, `PUT .../ad-design` | — | 0 | ➖ |
| | | Duplicate, bulk, import, background job creation | none in code (AI agents do not create jobs) | — | — | n/a |
| `candidates.total.max` | `candidates` rows of the org | Manual create | `POST api/candidates` | `CandidateService.CreateAsync` (duplicate email detected **before** consuming) | 1 | ✅ |
| | | Apply form in the panel | `POST api/candidates/from-apply-form`, `POST api/applications/from-apply-form` | `CandidateService.CreateAsync` | 1 (409 on duplicate, no consumption) | ✅ |
| | | Lead → candidate conversion (manual) | `POST api/sourcing/leads/{id}/convert-to-candidate` | `SourcingService.ConvertLeadToCandidateAsync` (new-candidate branch) | 1 | ✅ |
| | | Lead → candidate conversion (AI agent Aria, scheduled or manual run) | `AiAgentService.ExecuteAriaAsync` → same service | same; on denial Aria stops converting and the leads stay unconverted (recoverable) | 1 | ✅ |
| | | Already-converted lead / repair path | same | re-associates the existing candidate | 0 | ➖ |
| | | Add application to an existing candidate | `POST api/candidates/{id}/applications`, `POST api/applications` | — | 0 | ➖ |
| | | Resume upload | `POST api/candidates/{id}/resume` | updates an existing candidate | 0 | ➖ |
| | | Public apply (careers page) | `POST api/public/jobs/{jobId}/apply` | creates a **sourcing lead**, not a candidate: recoverable intake, nothing discarded | 0 | ➖ |
| | | WhatsApp intake | `POST api/integrations/whatsapp/inbound` → `WhatsAppInboundService` | creates a sourcing lead | 0 | ➖ |
| | | Manual / JSON lead import | `POST api/sourcing/leads`, `.../leads/json` | creates leads | 0 | ➖ |
| | | Delete candidate | `DELETE api/candidates/{id}` | `CandidateService.DeleteAsync` | — | 🔁 |
| | | Restore, bulk candidate import, integrations | none in code | — | — | n/a |
| `sourcing.campaigns.active.max` | `sourcing_campaigns` with status `active` | Create campaign | `POST api/sourcing/campaigns` | `SourcingService.CreateCampaignAsync` | 1 if created as active (default draft) | ✅ |
| | | Activate a local campaign | `PATCH api/sourcing/campaigns/{id}/status` | `SourcingService.PatchCampaignStatusAsync` | 1 for → active | ✅ |
| | | Create a Meta campaign | `POST api/marketing/meta/campaigns` | `MetaAdsService.CreateCampaignAsync` (+ `sourcing.meta_integration.enabled`) | 1 if Meta status ACTIVE (default PAUSED) | ✅ |
| | | Activate a Meta campaign | `POST api/marketing/meta/campaigns/{ref}/activate`, or the status patch of a Meta-linked campaign | `MetaAdsService.ActivateMarketingCampaignAsync` | 1 unless already active | ✅ |
| | | Pause, delete | `.../pause`, `DELETE ...` | — | — | 🔁 (counted live at the next check) |
| | | Update campaign fields | `PUT api/sourcing/campaigns/{id}` | no status field in the DTO | 0 | ➖ |
| `automation.workflows.active.max` | `nh_wf_definitions` with status `Published` | Create workflow | `POST api/workflow-definitions` | controller (+ `automation.enabled`) | 0 (always created as Draft) | ✅ (feature gate) |
| | | Publish | `POST api/workflow-definitions/{id}/publish` | controller (+ `automation.enabled`) | 1 | ✅ |
| | | Archive | `POST .../archive` | controller | — | 🔁 |
| | | Update draft, delete draft | `PUT`, `DELETE` | only drafts are editable | 0 | ➖ |
| `messaging.email_templates.max` | `message_templates` with channel email and `is_active = 1` | Create | `POST api/templates` | controller | 1 for an active email template | ✅ |
| | | Reactivate | `PUT api/templates/{id}` with `isActive: true` | controller | 1 for inactive → active (email) | ✅ |
| | | Delete / deactivate | `DELETE`, `PUT` | controller | — | 🔁 |

## 2. Boolean features

| Feature key | Paths gated | Enforcement point | Status |
|---|---|---|---|
| `ai.agents.enabled` | Hire an agent (`POST api/ai-agents/{id}/hire`), manual run (`.../run`), chat (`POST .../chat`), **scheduled runs** (`AriaScheduleHostedService` → `RunDueAgentsAsync`: skipped, not failed) | `AiAgentService` | ✅ |
| `automation.enabled` | Create and publish workflow definitions | `WorkflowDefinitionsController` | ✅ |
| `sourcing.meta_integration.enabled` | Create and activate Meta campaigns | `MetaAdsService` | ✅ |
| `jobs.screening_questions.enabled` | Create job screening questions (`POST api/jobs/{jobId}/bot-questions`) | `JobBotQuestionService.CreateAsync` | ✅ |
| Other booleans (`jobs.management`, `candidates.management`, `pipelines.kanban`, `tasks`, `candidates.export`, `ai.candidate_scoring`, …) | Core features of every plan, or read/export paths that must keep working when restricted | — | ⛔ not gated in Phase 3: gating core CRUD would turn a billing outage or a restricted subscription into a full lockout, and exports must stay available (§9). Phase 4 candidates |

## 3. Features not enforced (gaps, by design in Phase 3)

| Feature key | Why | What is needed |
|---|---|---|
| `users.hiring_manager.max` | No hiring-manager role exists (fixed roles: account_admin, supervisor, recruiter, sales) | Role model (product decision) |
| `org.departments.max`, `org.locations.max` | The entities exist only in Core HR (`nh_hr_departments`, `nh_hr_work_locations`) and are not linked to jobs (jobs keep free text). Enforcing ATS limits on Core HR would block a different module, which is still sold by the legacy plans | Link jobs to these entities, or a Core HR catalog decision |
| `pipelines.custom.max` | Only one pipeline per org exists | Multiple pipelines |
| `forms.application.max` | Fixed apply form plus per-job questions; there is no form builder to count | Form builder |
| `fields.custom.max`, `talent_pools.max`, `sourcing.landing_pages.max`, `analytics.custom_dashboards.max` | Not implemented in NextHire | Not built (spec §15: do not build features just to limit them) |
| `messaging.whatsapp_templates.max` | Local text templates only; approved Twilio content templates are not modelled | Template model |
| `messaging.whatsapp.numbers.max` | One Twilio connection per org, configured outside the API | Number management |
| `storage.bytes.max` | Resume and document sizes are not stored | Store sizes, then count |
| Consumption: `ai.tokens.monthly`, `messaging.email.monthly`, `messaging.whatsapp.monthly`, `automation.executions.monthly` | Phase 4. Abstractions are ready (`IUsageReservationService`); see the integration doc §10 | Phase 4 |

## 4. Seat policy

- A seat is a NextHire user of the organization: an active member **or a pending invitation** (`BillingEnforcement:CountPendingInvitesAsSeats`, default `true`).
  This prevents sending more invitations than the plan allows. Revoking an invitation frees the seat.
- Acceptance turns the pending row into a member: same row, same seat, no double count.
- Concurrency: the count → check → Nexa invite → upsert sequence runs under the per-organization lock, so two concurrent invites at N−1/N cannot both pass.
- Membership is owned by Nexa-Api and shared by every product. NextHire therefore enforces seats at **its own** invitation point.
  Nexa-Api's membership endpoints are not changed, so LeadSphere and other products keep their behaviour.
