# Backend contract changes for finalized ERD v2

This backend-first update follows [business specification v2](<../../others/workflow_basic/Real Estate CRM — Business Rules & System Flow.md>) and the [finalized ERD](../../others/real_estate_crm_erd_simplified.html). The model/migration alignment is described in [schema notes](finalized-erd-v2-schema.md). It is not a claim that every documented workflow or access rule is implemented.

The subsequent [Part 01 workflow implementation](../../docs/development/part01-implementation.md) connects Contact capture/reuse, Draft/publication, pre-opportunity qualification and Open Inquiry creation through the staff UI and API. It uses the existing v2 schema without another migration.

The [Part 02 workflow implementation](../../docs/development/part02-implementation.md) adds Open stage progression, exclusive Reservation/Closing, generated stage history and the optional Viewing-completion prompt. It also uses the existing schema; its delivery record distinguishes source, test and real-provider evidence.

The [Part 03 workflow implementation](../../docs/development/part03-implementation.md) adds explicit Won/Lost closure commands, automatic competing losses, Open-only commission-rate editing and computed Won commission. It preserves the existing schema and protected generic PUT fields.

The [Part 04 workflow implementation](../../docs/development/part04-implementation.md) adds Manager/Admin reopening and staff withdrawal controls, preserving the existing release/republication paths and schema.

The [Part 05 workflow implementation](../../docs/development/part05-implementation.md) completes ordinary Activity maintenance/scheduling and follow-up views, with authoritative performer/visibility checks, derived clocks and owner-confirmed inactivity. No new entity or background job is introduced.

The [Part 06 workflow implementation](../../docs/development/part06-implementation.md) adds contextual Note maintenance, private Document upload/download/retention and bounded Admin user deactivation. The [approved attachment/storage decisions](../../docs/business/amendments/2026-11-29-attachments-and-storage.md) record the changed Property append permission and configured local storage.

## Existing API shape changes

Routes continue to use cookie authentication, CSRF for writes, camelCase JSON and full PUT payloads. Old request shapes need updating; obsolete fields in the strict DTOs return validation errors.

| Resource | Request / response changes |
| --- | --- |
| Contacts | Type is Buyer, Seller or Both. LastName is required, with Email or Phone. Source is Walk-in, Referral, Website, Facebook, Phone or Other. Phone uses international `+` format and supported formatting separators are normalized before validation. Status is read-only; use IsManuallyInactive for a manual override. On creation an Agent's omitted OwnerId defaults to self; Manager/Admin supply an active Agent. Full PUT includes OwnerId and only Manager/Admin may reassign it. |
| Properties | City and PropertyType are required. Price and Bedrooms are nullable for Draft. Creation is Draft-only; omitted ListingAgentId defaults to an Agent creator, while Manager/Admin select an active Agent. Full PUT supports the basic Draft/Available/Withdrawn lifecycle, including positive-price publication. Seller may be Seller or Both; normal PUT cannot create Reserved/Sold or reopen Sold. |
| Opportunities | Creation is Open at the immutable INQUIRY stage; omitted StageId is resolved server-side and non-Inquiry creation is rejected. Omitted AgentId defaults to the buyer owner; only Manager/Admin may choose another active Agent. OfferAmount is optional at Inquiry and positive when provided. Buyer may be Buyer or Both. Status, FinalPrice, LostReason, ClosedAt and CommissionRate remain server-managed. |
| Activities | OccurredAt is removed. Provide Subject, ContactId, UserId and at least ScheduledAt or CompletedAt as UTC. OpportunityId/PropertyId are optional. Opportunity-linked activities use its buyer/property; property-only activities use its seller. Viewing requires Opportunity. CreatedById is taken from the authenticated session. Generated history fields are read-only. |
| Users | Phone and IsActive are exposed through directory DTOs. Phone is backed by Identity's PhoneNumber and persisted in the Phone column. Deactivated users cannot log in or use existing cookies; deleting a directory user deactivates it and retains Identity/history. |
| PipelineStages | Responses include immutable Code and SortOrder. The migration supplies six seed stages. The API supports GET and Admin-only name updates; POST/DELETE/custom stage creation and reorder are removed. |
| Audited resources | Responses expose CreatedAt, UpdatedAt and IsDeleted. Requests do not accept them. PUT preserves CreatedAt and other server-managed fields. Ordinary deletions soft-delete, subject to retention guards. |
| Documents | Private managed uploads use the existing Document/uploader/audit model. Logical target and uploader are immutable; responses omit FilePath. Metadata reads/downloads require current target visibility. There is no replacement or metadata PUT endpoint. |

## Persistence compatibility and safeguards

- New opportunity creation snapshots required deployment configuration `DefaultCommissionRate` as a fraction in `[0,1]`. Missing/invalid configuration rejects opportunity creation with a safe 503; it does not prevent migration tooling or startup. Changing the configuration does not rewrite existing rates. Generic PUT preserves outcome/rate data rather than replacing it with DTO defaults.
- Contact creation derives Lead or manual Inactive. Contact updates and supported property/opportunity writes recompute Inactive > Client > Active > Lead from current related records. Email is trimmed/lowercased; blank channels become null. Visible duplicate matches include a safe `existingContactId` ProblemDetails extension for deliberate reuse; hidden matches expose no identifier or private Contact details. Unique indexes still protect concurrent writes.
- Agents read/edit their own Contacts and opportunities and edit their own listings. Other listings remain readable, with private seller summaries redacted. An assigned opportunity Agent may retain its unchanged private buyer reference without gaining access to that Contact; replacement buyers require visibility. Property/opportunity writes, affected Contact status and required price/assignment System history commit atomically.
- A first Inquiry may target Available or Reserved without changing reservation state. A new attempt after a closed buyer/property pair requires Available. A second non-deleted Open pair is rejected by a friendly check and the database index.
- Opportunity full PUT remains supported. Stage movement permits forward skips or one position backward, using fixed Code/SortOrder. Offer and later destinations require a positive OfferAmount. Same-stage offer saves create no Stage Change entry. Draft/Withdrawn/Sold block normal progression. Generic outcome fields remain protected.
- Reservation and Closing share one exclusive phase. Entry requires Available and no other Open holder; the same transaction makes the listing Reserved. Closing → Reservation retains it; Reservation → Negotiation releases only the exact holder's reservation. A property cannot be relinked while the old or destination stage is exclusive. Reservation conflicts return safe 409 field errors without revealing competing records.
- Opportunity writes and listing mutations serialize on the affected property rows inside their transaction, then validate fresh state. Participating operations acquire Properties first, then sorted Opportunity rows, then sorted affected Contacts; a changed property association is a safe conflict. Each actual stage change creates one immutable generated Activity with stage IDs, event description, old/new outcome/offer/property state, responsible Agent and authenticated initiator. Contact recomputation and history commit or roll back with the transition. No process-local reservation lock or schema migration is used.
- Activity creation preserves authenticated authorship. Completion requires the fresh persisted assigned Agent, including a task created by another author; that exception permits changing only completion time while other writable values remain identical. Reassignment and completion must be separate saves. Author/Manager/Admin may edit other metadata. Existing completion is distinguished from a new completion so a Manager can correct completed metadata without impersonating the performer. A completed performer's UserId cannot change, and generic PUT cannot clear CompletedAt. Clients cannot create System/Stage Change types or mark ordinary entries as generated. Generated history cannot be edited/deleted.
- An assigned Agent may read Activities on their visible opportunity and use that opportunity's exact retained buyer/property target for a linked Activity even when the buyer Contact is private. This grants no Contact detail access or unrelated private target. Completing a linked Viewing prompts optional ordinary progression to Viewing if the opportunity is earlier; completion persists if that offer is declined or progression fails.
- Note request targets are limited to Contact, Property or Opportunity with a positive EntityId. Scoped reads and creation validate target visibility; creation also checks authenticated authorship. Existing author/Manager guards and the edit window remain in force.
- Retention checks include soft-deleted references. Contacts with related properties, opportunities, activities or retained attachments cannot be deleted. Reserved/Sold properties and Open opportunities cannot be deleted. Referenced targets remain retained. Generic PUT does not expose outcome or rate fields.

## Part 03 outcome and commission commands

These cookie/CSRF-protected commands return 200 with the authorized target's normal OpportunityResponse. A new nullable `commissionAmount` is computed on the server for Won only; it is null for Open/Lost and is never stored in a new column.

| Command | Request and behavior |
| --- | --- |
| `POST /api/Opportunities/{id}/won` | Required `finalPrice` > 0, maximum `9999999999999999.99`, at most two fractional places. Only an Open Closing opportunity that solely holds its Reserved listing can win. It becomes Won with server UTC ClosedAt; Property becomes Sold; every other Open opportunity on that listing becomes Lost with `Property sold`, cleared FinalPrice and server UTC ClosedAt. Already-closed competitors remain unchanged. |
| `POST /api/Opportunities/{id}/lost` | Required exact `lostReason`: Price, Bought elsewhere, Financing, Changed mind, Property sold, No response or Other. Any Open stage may close, including against Draft/Withdrawn/Sold or inconsistent reservation state. Only a proven sole exclusive holder releases Reserved to Available; otherwise listing state is preserved. |
| `PUT /api/Opportunities/{id}/commission-rate` | Manager/Admin only; required fractional `commissionRate` in 0..1 with at most six fractional places; Open only. It changes that snapshot, never the deployment default or another deal. An unchanged numeric rate is a no-op without a new event. |

New command DTOs reject unmapped fields and excess significant fractional precision; insignificant trailing zeros are accepted. Missing/hidden targets return 404; Agent rate editing returns 403; invalid inputs/stage return 400; closed targets, invalid winning reservation or concurrency/association conflicts return 409. Existing generic PUT closed-error behavior remains compatible. Repeat closure does not create another event.

Outcome(s), property state, all affected buyer/seller status recomputation and immutable System histories share one transaction. Outcome closure retains the stage and does not fabricate Stage Change history. Each automatic loss records its own responsible Agent and the initiating authenticated user; no hidden competitor identifiers are returned. Generated events retain the existing immutability/access rules. Rate changes also receive transactional System history.

Won commission uses decimal `FinalPrice × CommissionRate`, rounded once to two decimals with the [user-approved half-up rule](../../docs/business/amendments/2026-11-26-commission-rounding.md); exact 0.005 becomes 0.01. No client float calculation or retrospective default rewrite is used.

## Part 04 reopening and withdrawal

`POST /api/Opportunities/{id}/reopen` accepts only `{ "reason": string }` through the staff cookie/CSRF pipeline. Manager/Admin are required in both controller and service. The trimmed reason must be nonblank and at most 2000 characters; unmapped fields are rejected. Success returns 200 with the normal bounded target OpportunityResponse. Invalid reason returns 400, Agent access 403, missing target 404, and state/pair/winning-identity/concurrency failures 409.

- A Lost target requires its property to be Available. A Won target requires Sold and must be the sole nondeleted Won deal on that property; contradictory winners are rejected without repair. Neither may reopen when another nondeleted Open opportunity has the same buyer/property pair.
- The existing opportunity becomes Open at fixed-code Inquiry. FinalPrice, LostReason and ClosedAt clear. ID, buyer/property/Agent references, OfferAmount and the saved CommissionRate remain unchanged. Won reopening also makes its property Available. Other closed competitors remain closed. Computed earned commission becomes null while Open.
- Property/Opportunity/Contact locking, fresh validation, mutation, both buyer/seller status recomputation and history share one transaction. A failure rolls back the whole operation. The existing unique Open-pair index remains the final duplicate defense. A later independent withdrawal may validly follow reopening; ordinary progress on the Withdrawn listing remains blocked until republication.
- Every successful reopen creates exactly one immutable generated Stage Change Activity, with both stage IDs even for Inquiry → Inquiry. It records the supplied reason, old/new outcome, closure/financial/property facts, retained offer/rate, authenticated initiator and responsible Agent. No competitor identity is exposed. Repeat reopening returns conflict without another event.

Withdrawal continues through full `PUT /api/Properties/{id}`. The staff edit form now offers **Withdraw listing** for an existing Draft/Available listing. Reserved must first be released through its valid exclusive opportunity; Sold remains independently locked. A Withdrawn listing can **Publish listing** after positive-price validation. Creation remains Draft-only; no new withdrawal endpoint or reason requirement is introduced.

## Part 05 ordinary Activities and follow-up

Ordinary Activity CRUD keeps its existing request/response shape. Agent reads require both a visible target and being the author or responsible UserId; owning an opportunity alone does not expose other ordinary entries. Existing generated opportunity history remains visible to its assigned Agent. Manager/Admin retain wider access. Contact-only targets require Contact visibility; property-only targets require its visible seller Contact; a linked opportunity uses its exact buyer/property and can retain a private buyer without granting Contact access.

Create/update/delete checks run authoritatively inside the service transaction with fresh parent and Activity state. Locks follow Property → Opportunity → Contact → Activity. An association changed outside the discovered lock set causes a safe conflict. Parent deletion rechecks retained references after locking; Contact updates recheck current ownership after locking, so a stale former owner cannot overwrite reassignment through a manual-status edit. Generated events stay immutable for every role.

Existing full Activity PUT supports the narrow assigned non-author completion: only CompletedAt changes; Type, Subject, Details, target IDs, UserId and ScheduledAt match the fresh persisted row. Wrong persisted performer is forbidden, and a combined reassignment/completion returns a UserId validation error. Author or Manager/Admin may separately edit/reassign or soft-delete an ordinary visible entry. Completed performer/author are immutable; completed entries cannot be reset to pending. At least one UTC schedule/completion timestamp remains required. No new prohibition on future CompletedAt is added.

`GET /api/Activities/follow-up` returns a computed staff read model:

| Field | Meaning |
| --- | --- |
| `asOfUtc` | One server UTC evaluation time. |
| `contactFollowUps` | Visible Contact IDs, last completed Activity time, CreatedAt fallback/reference time and `inactivitySuggested`. Only the current owner of a non-manually-inactive Contact receives a true suggestion at reference time ≤ asOf minus 90 days. |
| `opportunityFollowUps` | Visible Opportunity IDs, last completed linked Activity time, CreatedAt fallback/reference time and `isStale`. Only Open opportunities at reference time ≤ asOf minus 14 days are stale. |
| `overdueActivities` / `upcomingActivities` | Visible unfinished ordinary scheduled Activities assigned to the authenticated UserId, sorted by schedule/ID. Overdue is strictly before asOf; upcoming is at or after it. CreatedById does not select the worklist. |

Both clocks use all nondeleted completed target Activities, including generated and caller-hidden entries, without returning hidden event identities/details. Future scheduled-only work does not reset either clock. Viewing/dismissing a suggestion changes no status. Owner confirmation uses the existing full Contact PUT with `isManuallyInactive:true` and fresh writable fields; existing manual edits/reactivation remain independent of clock eligibility. Clearing the flag recomputes the documented status priority. No automatic inactivity job or persisted dismissal field is added.

## Part 06 Notes, Documents and retained access

Notes retain GET/POST/full PUT/DELETE routes, with optional paired `entityType`/`entityId` collection filters. Reads follow target visibility. New Property Notes/Documents require the listing owner or Manager/Admin; other staff keep their existing read access. This approved restriction changes the earlier Note-create behavior. Visible Contact/Opportunity targets can receive new attachments, including correction Notes and new Documents on a Won opportunity.

Note creation verifies authenticated author. Updates reject changed AuthorId/EntityType/EntityId with 400 rather than silently ignoring attempted retargeting. Author or Manager/Admin may edit Body only while `now <= CreatedAt + 24 hours`, using one UTC decision after locking, and while the target is editable: owned/managed Contact; owned/managed Property in Draft/Available/Withdrawn; assigned/managed Open Opportunity. Reserved/Sold Property or closed Opportunity edits and expired notes return 409 with correction guidance. Author/Manager deletion requires visible target and soft-deletes; the edit window/closed-target rule does not introduce an extra Note deletion ban.

| Document route | Behavior |
| --- | --- |
| `GET /api/Documents` | Scoped metadata array, optionally filtered by paired `entityType`/`entityId`. |
| `GET /api/Documents/{id}` | Bounded metadata only: ID, logical target, category, filename, uploader ID and audit fields. No physical path, opaque key or raw URL. |
| `POST /api/Documents` | Exactly one streamed multipart file plus `entityType`, `entityId`, `category`; no other fields. Uploader is server-derived. Returns 201 metadata. |
| `GET /api/Documents/{id}/download` | Current target authorization and managed-file open under short locks, then authenticated attachment streaming outside the transaction. Safe filename, format-derived MIME and nosniff; no static storage route. |
| `DELETE /api/Documents/{id}` | Uploader or Manager/Admin with target visibility; metadata soft deletion retains bytes. Direct attachment to a currently Won opportunity returns 403 for every role. |

There is no Document PUT/replacement route (405). New uploads to Won are allowed and immediately protected against deletion. This does not automatically protect every related Contact/Property Document. Retained Notes/Documents, including soft-deleted metadata, continue protecting their logical targets from prohibited deletion.

Categories are ID, Offer, Contract, Title, Photo, Other. Supported formats are PDF, JPG/JPEG, PNG and DOCX; file bytes must match bounded structural checks. File limit is **10 MB = 10,000,000 bytes**, inclusive, with a separate 10,100,000-byte multipart envelope allowance. Empty/invalid files, malformed multipart, duplicate/unexpected form fields and spoofed uploader/path fields return 400; file excess returns 413. DOCX validation checks required OpenXML parts with DTD/resolvers disabled, no ZIP extraction, at most 2048 entries and bounded required XML parts. Format checks do not claim antivirus scanning.

`DocumentStorage:RootPath` configures the approved private normal folder `C:/J_Test/CRM_portfolio/CRM/CRM/App_Data/Documents`, outside wwwroot. Configuration/startup does not create it; authorized upload does. FilePath stores only an application-generated opaque key. Absolute/traversal/unmanaged keys and unsafe reparse paths are rejected; no client path is followed. Test hosts override the folder unconditionally with isolated roots. Unconfigured/unavailable storage returns 503; missing authorized bytes returns controlled 404 without a physical-path leak.

Notes/Documents use existing Property → Opportunity → Contact → attachment-row locking and fresh access/outcome checks. Upload stages bounded bytes before DB locks, publishes a unique complete private file before metadata commit, and cleans only request-created files after known precommit failure. Unknown commit outcome retains bytes rather than deleting potentially committed content. Allowed ordinary soft deletion never purges bytes; no sweeping/purge job is introduced. Parent creation/deletion, Note edit versus closure and Document deletion versus Win are serialized through shared parent locks.

Admin-only **Settings → User access → Deactivate user → Confirm deactivation** uses the existing Users DELETE operation, which sets inactive state and retains identity/history. No provisioning/role-management redesign is added; inactive users fail fresh login and existing-cookie checks. Ownership/assignment controls and generated-history protections remain unchanged.

## Remaining workflow work

Parts 01–06 do not establish complete reporting, provisioning or portal behavior. The delivery records state the tested workflow scope and actual verification limits; they do not claim the entire CRM is production-complete or introduce an external storage, antivirus or purge service.

Part 01 adds owner-scoped Contact/opportunity access, listing write scope, assignment guards and target visibility for the existing qualification/Note paths. These changes do not establish complete production provisioning, every account lifecycle, document storage or all attachment workflows. The Document table still does not implement file safety or external storage by itself.

## Frontend compatibility

The Part 01 staff pages and typed services now use Buyer/Seller/Both, computed Contact status, City/PropertyType, nullable Draft values and ScheduledAt/CompletedAt. Contacts exposes pre-opportunity qualification Activities; Listings supports Draft save/edit/publication; Pipeline creates fixed Open Inquiry opportunities without a mandatory offer. Manager/Admin can reach the staff workspace, while public signup remains Agent/Buyer/Seller only.

The Pipeline also supports **Edit offer → Save offer**, valid forward/back-one stage choices, visible Property status, readable generated history and optional **Move to Viewing / Keep current stage** after Viewing completion. Controls identify the buyer so competing opportunities for one listing remain distinguishable. A saved mutation followed by a failed secondary refresh is reported as saved and offers a read-only Refresh action.

Selected Open opportunities offer **Mark as Won → Final price (₱) → Confirm Won** when Closing/Reserved, and **Mark as Lost → Lost reason → Confirm Lost** at every stage. Manager/Admin can **Edit commission rate → Commission rate (decimal) → Save commission rate**. Closed views show saved outcome, timestamp, price/reason, property state and server Won commission, with scalar/outcome edit controls removed. Existing ordinary Activity/Note behavior is retained.

For closed Won/Lost, Manager/Admin can **Reopen opportunity → Reopening reason → Confirm reopen**, with **Cancel reopening**. Agent does not receive this control. Validation/conflict preserves entered reason; success uses the authoritative response and existing saved-but-refresh-failed handling. **Listings → Edit → Withdraw listing** exposes eligible withdrawal; Withdrawn **Edit → Publish listing** remains the republication path. Reserved rows explain: **Release the reservation before withdrawing.**

Activity controls are shared across **Contacts → Activities**, **Listings → Activities** and the selected Pipeline opportunity. They support scheduled/completed timing, authorized **Edit activity → Save changes**, separate assignment saves, **Complete task**, and **Delete activity → Confirm delete**. Generated history has no mutation controls. Dashboard **Overdue work**, **Upcoming work** and **Stale opportunities** use the server read model and working actions; no separate Tasks page is introduced. Owners see **No completed activity in 90 days → Mark inactive → Confirm inactive / Keep active**. Successful mutations update the returned state before secondary refreshes; read failures do not invite duplicate saves.

**Notes & documents** opens on Contact/Listing rows and appears for a selected Pipeline opportunity. Notes support **Add note / Edit note / Add correction / Delete note** under their distinct rules. Documents support **Upload document → Category / File → Upload**, **Download** and permitted **Delete document**. Direct-Won rows show **Retained on a Won opportunity**. Other Agents' Property panels retain reads while hiding append controls. Stable target/note/document row hooks support testing; successful metadata updates precede secondary refresh notices.

The directly affected Dashboard/history consumers use v2 timestamps/statuses and nullable values. The recent PHP Price display and seller-only picker behavior are retained. Buyer/seller portal prototypes and broader reporting remain separate work. Builds and mocked browser fixtures are not proof of real persistence; consult each Part 01–06 delivery record for the actual isolated API/PostgreSQL/filesystem checks and limits.

## Integrated Parts 01–06 safeguards

The [complete workflow record](../../docs/development/complete-workflow-implementation.md) documents the current combined verification. Routes, request/response shapes, numeric JSON fields, EF model and schema remain unchanged.

- Property and Opportunity creation and buyer/seller replacement re-read the newly selected Contact's type and current visibility after the existing ordered Contact locks. Earlier controller checks are optimistic; a stale eligible/visible snapshot cannot authorize a new reference. Existing retained private references preserve their established exception. An omitted Opportunity Agent is resolved from the freshly locked buyer owner.
- Creation and changed ownership still require an active Agent and existing role permissions. An authorized ordinary update that retains its freshly read existing OwnerId, ListingAgentId or AgentId can retain that historical owner after deactivation. This does not reactivate the User, grant login, permit a new inactive assignment, override lifecycle locks or automatically reassign records. Contact/Property edit selectors show only that record's retained unavailable owner alongside active new-assignment choices, including when the active directory is empty.
- New Price and Offer text is checked against the exact mathematical value of its JSON number before create/edit. An unsafe conversion shows an error, preserves the entered text and sends no save, matching the established FinalPrice protection. Safe amounts and blank nullable Draft Price/Inquiry Offer retain their existing rules; no new business rounding convention or lower monetary schema limit is introduced.

The unchanged numeric GET contract cannot reconstruct every `NUMERIC(18,2)` value exactly after ordinary JavaScript number parsing. The new submission guards are not a full lossless response/read-edit contract redesign. This compatibility limit is disclosed in the combined implementation record and user testing guide.
