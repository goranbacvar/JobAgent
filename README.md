# Hermes Job Agent — `HermesOrchestrator`

> A multi-tenant, AI-powered job-search platform. Every user gets an isolated **Hermes agent**
> whose memory, state and configuration are persisted in SQLite and **hydrated into a disposable
> filesystem workspace only while a search or chat is running**.

The solution is a .NET 10 application composed of a Blazor Server UI, an ASP.NET Core API, a
Hangfire scheduler, an EF Core/SQLite persistence layer, and an orchestration service that drives
the external **Hermes CLI** as an ephemeral child process.

---

## Table of contents

1. [What the product does](#1-what-the-product-does)
2. [System context](#2-system-context)
3. [Layered architecture](#3-layered-architecture)
4. [End-to-end workflows](#4-end-to-end-workflows)
   - [4.1 Onboarding & authentication](#41-onboarding--authentication)
   - [4.2 Scheduled job search](#42-scheduled-job-search)
   - [4.3 Hydrate → Execute → Dehydrate](#43-hydrate--execute--dehydrate)
   - [4.4 Chat proxy](#44-chat-proxy)
   - [4.5 Kanban & real-time dashboard](#45-kanban--real-time-dashboard)
   - [4.6 Billing lifecycle](#46-billing-lifecycle)
   - [4.7 Request pipeline](#47-request-pipeline)
5. [Scheduling & concurrency topology](#5-scheduling--concurrency-topology)
6. [Data model](#6-data-model)
7. [Solution structure](#7-solution-structure)
8. [Technology stack](#8-technology-stack)
9. [Prerequisites](#9-prerequisites)
10. [Quick start](#10-quick-start)
11. [Configuration reference](#11-configuration-reference)
12. [Database & startup bootstrapping](#12-database--startup-bootstrapping)
13. [Hermes CLI integration](#13-hermes-cli-integration)
14. [API reference](#14-api-reference)
15. [SignalR hub](#15-signalr-hub)
16. [Background processing](#16-background-processing)
17. [UI routes](#17-ui-routes)
18. [Security & access control](#18-security--access-control)
19. [Observability & alerting](#19-observability--alerting)
20. [Deployment & scaling](#20-deployment--scaling)
21. [Troubleshooting](#21-troubleshooting)
22. [Known limitations & roadmap](#22-known-limitations--roadmap)

---

## 1. What the product does

| Capability | Description |
|---|---|
| **AI job discovery** | A scheduled agent searches job boards and the open web for roles matching each user's title, country, work mode and employment type. |
| **Per-user agent isolation** | Every user has a dedicated `AgentProfile` (persona, memory, state DB, cron schedule, model, API key). |
| **Hydrate-on-demand execution** | Agent files exist on disk only during a task. Long-term memory is a zip blob in SQL; live state is `state.db`. |
| **Tavily job search + CLI fallback** | Primary search uses the Tavily Search API (locale-aware, profile-driven queries, once per 24 h). If unavailable, the Hermes CLI runs a full agent turn. |
| **Kanban pipeline** | Found → Applied → Interview → Offer, with drag-and-drop, multi-select, batch delete and notes. |
| **AI summaries ("insights")** | Raw results are summarized through OpenRouter into concise, ordered insights stored per user. |
| **Live activity terminal** | The dashboard polls append-only `AgentLog` rows every 3 s to show the search process in real time. |
| **Subscriptions** | Stripe Checkout onboarding, a daily recurring-charge job, dunning retries and a paywall guard middleware. |
| **Admin console** | Aggregate job/agent metrics, 7-day trend, per-user activity, manual search triggering, billing overview. |
| **OAuth sign-in** | Optional Google / Facebook login with automatic user + agent provisioning. |

---

## 2. System context

```
                                   ┌──────────────────────────────────────────────┐
                                   │                End users                     │
                                   │  (browser · Blazor Server interactive UI)    │
                                   └───────────────────┬──────────────────────────┘
                                                       │ HTTPS / WebSocket
┌──────────────────────────────────────────────────────▼───────────────────────────────────────┐
│                              Hermes.Web  (ASP.NET Core, .NET 10)                             │
│                                                                                              │
│  Razor Components   Controllers        AgentHub (SignalR)      Hangfire Dashboard            │
│  /landing /dashboard /api/*            /hubs/agent             /hangfire (local only)        │
│  /profile-creation /admin                                                                     │
└──────┬───────────────────────────────┬───────────────────────────────┬───────────────────────┘
       │                               │                               │
       │ call                          │ enqueue / schedule            │ HTTP
┌──────▼──────────────────────┐ ┌──────▼──────────────────────┐ ┌──────▼─────────────────────────┐
│ Hermes.Infrastructure       │ │ Hangfire (SQLite storage)   │ │ External services              │
│                             │ │                             │ │                                │
│ • HermesOrchestratorService │ │ • agent-{userId} recurring  │ │ • Tavily Search API            │
│ • TavilySearchService       │ │ • billing-monthly (daily)   │ │ • OpenRouter (chat completions)│
│ • OpenRouterClient          │ │ • queues: default,          │ │ • Stripe (payments, webhook)   │
│ • StripeBillingService      │ │           agent-tasks       │ │ • SMTP (alerts)                │
│ • ProcessRunner (Hermes CLI)│ └─────────────────────────────┘ │ • Google / Facebook OAuth      │
│ • FileSystemManager         │                                 └────────────────────────────────┘
│ • WorkspaceCleanupService   │
└──────┬──────────────────────┘
       │
┌──────▼───────────────────────┐   ┌───────────────────────────────────────────────────────────┐
│ SQLite  hermes.db (EF Core)  │   │ Ephemeral filesystem                                      │
│                              │   │                                                           │
│ Users, profiles, insights,   │   │ hermesworkspaces/{userId}/  ← hydrated only during task   │
│ jobs, prefs, logs, payments  │   │ ~/.hermes/profiles/{userId-no-dashes}/ ← CLI profile dir  │
└──────────────────────────────┘   └───────────────────────────────────────────────────────────┘
```

---

## 3. Layered architecture

Dependencies point inward; `Hermes.Web` depends on `Hermes.Infrastructure`, which depends on
`Hermes.Core`. `Hermes.Core` has **zero** external dependencies.

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ Hermes.Web                                                                   │
│                                                                              │
│  Components/   App.razor, Routes.razor, MainLayout, ChatPanel, AgentSettings │
│  Pages/        Landing, ProfileCreation, BillingSetup, Dashboard, Admin…     │
│  Controllers/  AgentProxy, Auth, Billing, Jobs, JobPreferences, Admin, Logs  │
│  Hubs/         AgentHub                                                      │
│  Services/     SignalRNotificationService, UserAccessService,                │
│                BillingAccessGuardMiddleware                                  │
└───────────────────────────────┬──────────────────────────────────────────────┘
                                │
┌───────────────────────────────▼──────────────────────────────────────────────┐
│ Hermes.Infrastructure                                                        │
│                                                                              │
│  Services/  HermesOrchestratorService  ← Hydrate/Execute/Dehydrate engine    │
│            TavilySearchService         ← localized multi-profile search      │
│            OpenRouterClient            ← insight summarization               │
│            StripeBillingService        ← recurring charges + webhooks        │
│            ProcessRunner               ← Hermes CLI process host (semaphore) │
│            FileSystemManager           ← workspace pack/unpack/cleanup       │
│            HangfireSchedulerService    ← recurring job registration          │
│            AlertService                ← SMTP alerts                         │
│            WorkspaceCleanupService     ← background sweeper                  │
│  Jobs/      SearchCronJob, BillingCronJob                                    │
│  Persistence/ AppDbContext, EfRepository<T>, InsightRepository               │
│  DependencyInjection.cs  ← AddHermesInfrastructure()                         │
└───────────────────────────────┬──────────────────────────────────────────────┘
                                │
┌───────────────────────────────▼──────────────────────────────────────────────┐
│ Hermes.Core                                                                  │
│                                                                              │
│  Entities/     UserSettings, AgentProfile, AgentInsight, Job, JobPreferences,│
│                AgentLog, BillingPayment                                      │
│  Interfaces/   IAgentOrchestrator, ITavilySearchService, IBillingService,    │
│                IInsightRepository, IRepository<T>, IAlertService,            │
│                IAgentNotificationService                                     │
│  Constants/    HermesPaths                                                   │
└──────────────────────────────────────────────────────────────────────────────┘
```

---

## 4. End-to-end workflows

### 4.1 Onboarding & authentication

```
  User                Hermes.Web / AuthController           SQLite                  Stripe
   │                            │                             │                        │
   │ GET /  (HomePage)          │                             │                        │
   ├───────────────────────────►│  any active AgentProfile?   │                        │
   │                            ├────────────────────────────►│                        │
   │                            │                             │                        │
   │        none ───────────────┴──► redirect /profile-creation                         │
   │        exists ─────────────────► redirect /chat                                     │
   │                            │                             │                        │
   │ GET /profile-creation      │                             │                        │
   │  ├─ Manual signup ────────►│ POST /api/agentproxy/register                        │
   │  │                         │   • create UserSettings (SHA-256 password hash)      │
   │  │                         │   • create AgentProfile (soul, cron, model)          │
   │  │                         │   • PrepareWorkspaceAsync + register Hangfire job    │
   │  │                         │   • TriggerJobNow + set hermes_user_id cookie        │
   │  │                         │                             │                        │
   │  ├─ Google ───────────────►│ GET /api/auth/google-login                           │
   │  │                         │   └─► Google OAuth challenge (/signin-google)        │
   │  │                         │ GET /api/auth/google-callback                        │
   │  │                         │   • existing GoogleId? → set cookie → /dashboard      │
   │  │                         │   • new → auto-provision user+agent → /landing        │
   │  │                         │                             │                        │
   │  └─ Facebook ─────────────►│ GET /api/auth/facebook-login                         │
   │                            │   └─► Facebook OAuth (/signin-facebook)              │
   │                            │ GET /api/auth/facebook-callback                      │
   │                            │   • same existing/auto-provision logic                │
   │                            │                             │                        │
   │ GET /landing?userId=…      │  save JobPreferences        │                        │
   │  (title, countries,        ├────────────────────────────►│  resets               │
   │   work mode, job types)    │                             │  LastTavilySearchUtc   │
   │                            │  POST /api/agentproxy/search-now                     │
   │                            ├────────────────────────────►│                        │
   │                            │                             │                        │
   │  BillingAccessGuardMiddleware (all guarded GET pages)    │                        │
   │  isPaid = BillingEnabled && status=="active" &&          │                        │
   │           EXISTS(succeeded payment)                      │                        │
   │  not paid ──► redirect /billing-setup?userId=…           │                        │
   │                            │  POST create-checkout-session ──────────────────────►│
   │                            │  POST confirm-checkout ────────────────────────────►│
   │                            │   • store customer + payment method                 │
   │                            │   • NextBillingDateUtc = +1 month                   │
   │                            │   • insert succeeded BillingPayment                 │
   │ GET /dashboard?userId=…    │                             │                        │
   └───────────────────────────►│                             │                        │
```

**Authentication model**

* A single non-cookie scheme `NoOp` is always registered as `DefaultScheme`, so the app never
  issues an unexpected external challenge.
* Google/Facebook handlers are registered **only** when their credentials are present. Their
  sign-in scheme is also `NoOp`, and their callback paths (`/signin-google`, `/signin-facebook`)
  are distinct from the controller endpoints.
* Application identity is the `hermes_user_id` cookie (HttpOnly, SameSite=Lax, 30 days).
* `UserAccessService.CanAccessUserAsync(targetUserId)` allows the request when:
  * no cookie is present (legacy compatibility), or
  * the cookie user equals the target, or
  * the cookie user has `Role == "admin"`.

---

### 4.2 Scheduled job search

This is the core business workflow. It is triggered either by Hangfire (every 4 hours by default)
or manually (`POST /api/agentproxy/search-now`, admin trigger, registration, agent toggle-on).

```
                    ┌───────────────────────────────────────────────┐
                    │ Hangfire  RecurringJob  agent-{userId}        │
                    │ cron: 0 */4 * * *   (profile.CronSchedule)    │
                    └───────────────────────┬───────────────────────┘
                                            │ enqueue
                    ┌───────────────────────▼───────────────────────┐
                    │ SearchCronJob.RunSearchTask(userId)           │
                    │  profile missing or IsActive == false ? ──────┼──► exit
                    └───────────────────────┬───────────────────────┘
                                            │
                    ┌───────────────────────▼───────────────────────┐
                    │ Orchestrator.ExecuteSearchTaskAsync(userId)   │
                    └───────────────────────┬───────────────────────┘
                                            │
                       log: "🤖 Starting job search…"
                                            │
             ┌──────────────────────────────▼───────────────────────────────┐
             │ Load JobPreferences                                           │
             │ Learn from previously "applied" jobs:                         │
             │   BuildSmartSearchTitle(baseTitle, appliedJobs)               │
             │   → appends up to 5 companies (OR-ed) + 5 title keywords      │
             └──────────────────────────────┬───────────────────────────────┘
                                            │
                     ┌──────────────────────▼───────────────────────┐
                     │ Tavily usable?                               │
                     │  API key set                                  │
                     │  && JobPreferences.JobTitle not blank         │
                     │  && (LastTavilySearchUtc is null              │
                     │      || now - last >= 24 hours)               │
                     └───────┬───────────────────────────┬───────────┘
                        yes  │                           │ no
             ┌───────────────▼──────────────┐   ┌────────▼───────────────────────────┐
             │ TavilySearchService          │   │ If key configured but throttled:   │
             │ .SearchJobsAsync(...)        │   │   AlertService → support email     │
             │                              │   └────────┬───────────────────────────┘
             │ For each enabled profile     │            │
             │ (SearchProfiles:*):          │            │
             │   • build localized query    │            │
             │   • include_domains          │            │
             │   • search_depth=advanced    │            │
             │   • POST api.tavily.com      │            │
             │ Merge + dedupe by URL        │            │
             │ No results → fallback query  │            │
             └───────────────┬──────────────┘            │
                             │                            │
                 results>0?  │                            │
              ┌──────────────┴──────────┐                 │
          yes │                         │ no              │
   ┌──────────▼───────────────┐  ┌──────▼─────────────────▼──────────────────┐
   │ BuildJobsJsonFromTavily  │  │ ExecuteHermesCliSearchAsync               │
   │ • drop non-Latin titles  │  │  1. HydrateWorkspaceAsync                 │
   │ • infer remote/hybrid    │  │  2. hermes -p {profile} chat -q           │
   │ • company from hostname  │  │       "Search for: … Save results to       │
   │ • keep relevance score   │  │        results.json" --yolo -Q            │
   │ • set LastTavilySearchUtc│  │  3. Read results.json                     │
   │   = now (24h lock)       │  │  4. DehydrateWorkspaceAsync               │
   └──────────┬───────────────┘  └──────┬───────────────────────────────────┘
              │                         │
              └───────────┬─────────────┘
                          │ rawData (JSON)
             ┌────────────▼──────────────────────────────────────────┐
             │ ParseResultsIntoJobsAsync                             │
             │  accepts {jobs|results|items|listings:[…]} or [ … ]   │
             │  dedupe by URL against existing Jobs                  │
             │  INSERT Job(Status="found")                           │
             └────────────┬──────────────────────────────────────────┘
                          │
             ┌────────────▼──────────────────────────────────────────┐
             │ OpenRouterClient.SummarizeResultsAsync                │
             │  system: "Extract 3–5 insights, <300 words"           │
             │  failure → first 500 chars of raw data                │
             └────────────┬──────────────────────────────────────────┘
                          │
             ┌────────────▼──────────────────────────────────────────┐
             │ INSERT AgentInsight(Summary, DataJson, SearchQuery)   │
             │ profile.LastError = null                              │
             │ used CLI? → Dehydrate : CleanupWorkspace (best effort) │
             └────────────┬──────────────────────────────────────────┘
                          │
             ┌────────────▼──────────────────────────────────────────┐
             │ SignalRNotificationService.SendNewInsightAsync        │
             │  → hub group {userId}  event "NewInsight"             │
             │ On exception → profile.LastError + "TaskError"        │
             └───────────────────────────────────────────────────────┘
```

**Search behavior rules**

* **Daily Tavily lock** — `AgentProfile.LastTavilySearchUtc` is set on a successful Tavily call and
  blocks further Tavily searches for 24 h. Saving job preferences resets it to `null`, so the next
  search is Tavily-backed again.
* **Smart learning** — the search title is enriched from previously `applied` jobs; the agent
  gradually drifts toward companies and keywords the user actually engages with.
* **Language filtering** — results containing CJK, Arabic, Hebrew, Cyrillic, Thai, Devanagari,
  Hiragana/Katakana or Hangul characters are discarded.
* **Deduplication** — jobs are deduplicated per user by URL before insertion.
* **Workspace hygiene** — a Tavily-only run never creates a filesystem workspace, but any stale
  directory is still removed.

---

### 4.3 Hydrate → Execute → Dehydrate

The platform's defining pattern: persistent agent memory lives in SQL; the filesystem copy is
disposable.

```
        COLD STATE (database only)                          HOT STATE (filesystem)
 ┌────────────────────────────────────┐          ┌────────────────────────────────────────┐
 │ AgentProfiles                      │          │ hermesworkspaces/{userId}/             │
 │  • SoulContent      (TEXT)         │          │  ├── SOUL.md      ← project hermes/    │
 │  • MemoryBlob       (zip BLOB)     │  hydrate │  ├── MEMORY.md    ← from zip           │
 │  • StateDb          (BLOB)         │ ───────► │  ├── USER.md      ← from zip           │
 │  • CronSchedule                    │          │  ├── state.db     ← from BLOB          │
 │  • SearchParameters                │          │  ├── config.yaml  ← project hermes/    │
 │  • OpenRouterModel                 │          │  └── results.json ← agent output       │
 └────────────────────────────────────┘          └────────────────────────────────────────┘
                 ▲                                                   │
                 │                  dehydrate                        │
                 │  • zip MEMORY.md + USER.md → MemoryBlob           │
                 │  • read state.db           → StateDb              │
                 │  • Directory.Delete(workspace, recursive: true)   │
                 └───────────────────────────────────────────────────┘
```

During hydration the orchestrator also provisions the **CLI profile directory**:

```
~/.hermes/profiles/{userId-without-dashes}/
   ├── config.yaml   ← copied from <repo>/hermes/config.yaml
   ├── SOUL.md       ← copied from <repo>/hermes/SOUL.md
   └── .env          ← OPENROUTER_API_KEY=<resolved key>
```

**Key resolution order for OpenRouter** (first non-empty wins):

1. `AgentProfile.OpenRouterApiKey`
2. `OPENROUTER_API_KEY` environment variable
3. `OpenRouter:ApiKey` configuration
4. `appsettings.json` parsed directly
5. `~/.hermes/profiles/orchestrator/.env`

**Key resolution order for Tavily:** `TAVILY_API_KEY` environment variable → `Tavily:ApiKey`
configuration.

**Workspace safety net:** `WorkspaceCleanupService` runs every 30 minutes and deletes any
`hermesworkspaces/*` directory whose last-write time is older than 1 hour.

---

### 4.4 Chat proxy

```
 User ──► POST /api/agentproxy/chat { userId, message }
              │
              ├─► UserAccessService.CanAccessUserAsync(userId) ── denied ──► 401
              │
              └─► Orchestrator.ProxyChatAsync
                     │
                     ├─ HydrateWorkspaceAsync(userId)        (cold → hot)
                     ├─ hermes -p {profile} chat -q "{message}" --yolo -Q
                     │      timeout 120 s, quotes escaped
                     ├─ ParseHermesResponse(stdout)
                     │      strips the trailing "session_id:" line
                     ├─ DehydrateWorkspaceAsync              (hot → cold)
                     └─ return { response }
                        on exception → cleanup workspace, propagate 500
```

> **Quiet-mode quirk:** the Hermes CLI can exit with code `1` even on success in `-Q` mode. Both
> `HermesOrchestratorService` and `ProcessRunner` therefore treat the run as failed **only** when
> the exit code is non-zero *and* stdout is empty.

The `/chat` page is gated to admins (`?admin=1`); regular users work through the dashboard.

---

### 4.5 Kanban & real-time dashboard

```
                          GET /dashboard?userId={id}
                                   │
                     ┌─────────────▼──────────────┐
                     │ Billing check              │
                     │ GET /api/billing/user/{id} │
                     │ not paid → paywall card    │
                     └─────────────┬──────────────┘
                                   │
        ┌──────────────────────────▼─────────────────────────────┐
        │ Initial load                                           │
        │  LoadKanban()       GET /api/jobs/{id}/kanban          │
        │  LoadConfig()       GET /api/jobpreferences/{id}       │
        │  LoadAgentStatus()  GET /api/agentproxy/status/{id}    │
        │  AutoStartAgentSearch()                                │
        │  if active && no Found jobs → TriggerSearchNow()       │
        └──────────────────────────┬─────────────────────────────┘
                                   │
        ┌──────────────────────────▼─────────────────────────────┐
        │ Timers (3 s)                                           │
        │  PollLogs()    GET /api/agentlog/{id}?sinceId=N        │
        │                 → append to terminal panel, auto-scroll │
        │  PollKanban()  GET /api/jobs/{id}/kanban               │
        │                 → StateHasChanged()                     │
        └────────────────────────────────────────────────────────┘

  Kanban interaction
  ┌──────────────┐  drag & drop   ┌──────────────┐
  │ Found        │───────────────►│ Applied      │  PUT /api/jobs/{jobId}
  │ Applied      │───────────────►│ Interview    │  body: { status }
  │ Interview    │───────────────►│ Offer        │
  │ any column   │──► trash zone ►│ (delete)     │  POST /api/jobs/batch-delete
  └──────────────┘                                     or DELETE /api/jobs/{id}
```

The server **also** publishes SignalR events (`NewInsight`, `TaskError`) to the per-user group.
The Blazor dashboard currently consumes REST polling; the hub is available to external or SPA
clients that prefer push notifications.

---

### 4.6 Billing lifecycle

```
                        POST /api/billing/create-checkout-session
                        POST /api/billing/confirm-checkout
       ┌──────────┐  ───────────────────────────────────────────────►  ┌──────────┐
       │ inactive │                                                     │  active  │
       └──────────┘  ◄───────────────────────────────────────────────  └────┬─────┘
            ▲          POST /api/billing/configure (BillingEnabled=false)     │
            │                                                                 │ billing-monthly
            │                                                                 │ (daily sweep)
            │                                                                 ▼
            │                                                     ┌────────────────────┐
            │                                                     │ charge due users   │
            │                                                     │ PaymentIntent      │
            │                                                     │ confirm + off-session
            │                                                     └─────┬────────┬─────┘
            │                                                     success│        │failure
            │                                                            ▼        ▼
            │                                              ┌──────────────┐  ┌──────────────┐
            │                                              │ status=active│  │  past_due    │
            │                                              │ failure=0    │  │  retry #1 +3d│
            │                                              │ next=+1 month│  │  retry #2 +7d│
            │                                              └──────────────┘  │  retry #3 +14d│
            │                                                                └──────┬───────┘
            │                                                                       │ failure #4
            │                                                                       ▼
            └───────────────────────────────────────────────────────────────  ┌──────────┐
                                                                                │ canceled │
                                                                                │ enabled=0│
                                                                                └──────────┘
```

Details:

* `BillingPayments` records every attempt (`pending`, `succeeded`, `processing`, `failed`).
* `POST /api/billing/webhook` accepts Stripe `payment_intent.succeeded` and
  `payment_intent.payment_failed`. Signature verification uses `Stripe:WebhookSecret` when present;
  otherwise the event is parsed without verification (development mode).
* The webhook maps back to a user through the PaymentIntent `metadata.userId`.
* `BillingAccessGuardMiddleware` blocks guarded **GET** pages unless the user is an admin or has
  `BillingEnabled && BillingStatus == "active" && at least one succeeded payment`.
* Subscription line items use `Stripe:PriceId` when configured; otherwise an inline monthly price
  built from `BillingAmountCents` (default **$19.90 USD**).

---

### 4.7 Request pipeline

```
HTTP request
   │
   ├─ ExceptionHandler("/Error")            (non-Development)
   ├─ HSTS                                  (non-Development)
   ├─ HttpsRedirection                      (non-Development)
   ├─ StaticFiles
   ├─ Authentication  (NoOp cookie + optional Google/Facebook)
   ├─ Authorization
   ├─ BillingAccessGuardMiddleware          (guarded GET pages only)
   ├─ Antiforgery
   ├─ ResponseCompression
   └─ Endpoint routing
         ├── MapRazorComponents<App>  → interactive server render mode
         ├── MapControllers           → /api/*
         ├── MapHub<AgentHub>         → /hubs/agent
         └── UseHangfireDashboard     → /hangfire (local requests only)
```

`BillingAccessGuardMiddleware` skips: `/api/*`, `/_*`, `/css`, `/js`, `/lib`, `/hubs`,
`/hangfire`, `/profile-creation`, `/landing`, `/billing-setup`, `/signin-google`,
`/signin-facebook`, `/privacy`, `/help`, `/favicon`, and all non-GET verbs.

---

## 5. Scheduling & concurrency topology

```
                    ┌──────────────────────────────────────────────────┐
                    │ Hangfire.SQLite storage  (Hangfire.db)          │
                    │                                                  │
                    │  RecurringJob "agent-{userId}"   cron per user   │
                    │  RecurringJob "billing-monthly"  Cron.Daily()    │
                    └───────────────────────┬──────────────────────────┘
                                            │  queues: default, agent-tasks
                    ┌───────────────────────▼──────────────────────────┐
                    │ Hangfire Server                                  │
                    │  WorkerCount = 20                                │
                    └───────────────────────┬──────────────────────────┘
                                            │
                    ┌───────────────────────▼──────────────────────────┐
                    │ ProcessRunner                                    │
                    │  static SemaphoreSlim(20, 20)                     │
                    │  hard cap on concurrent Hermes CLI processes      │
                    │  task timeout 300 s · chat timeout 120 s          │
                    │  TreeKill on timeout/cancel                       │
                    └──────────────────────────────────────────────────┘

  At startup: HangfireSchedulerHost → SyncAllAgentSchedulesAsync()
     1. RegisterOrUpdateBillingJob()
     2. For each IsActive AgentProfile → RegisterOrUpdateJob(userId, cron)
```

* Default per-user cadence is `0 */4 * * *` (every 4 hours at minute 0).
* Registering a profile enqueues an immediate run; toggling an agent on also re-registers and
  triggers it; toggling off removes the recurring job and marks the profile inactive.
* The dashboard at `/hangfire` is restricted to local requests
  (`LocalRequestsOnlyAuthorizationFilter`). The `Hangfire:Username` / `Hangfire:Password` settings
  are **not currently consumed** and should be removed or replaced with a real authorization filter
  before exposing the dashboard remotely.

---

## 6. Data model

All tables live in the application SQLite database (`hermes.db` by default). Primary keys are
`Guid` except `AgentInsight.Id`, `AgentLog.Id` and `BillingPayment.Id`.

```
UserSettings (PK UserId)
│
├─(0..1)── AgentProfile          PK UserId (FK, shared PK)
│             │
│             ├─(1..*)── AgentInsight    PK Id(int) · UserId · Summary · DataJson
│             │                                     SearchQuery · CapturedAt · IsRead
│             │
│             └─(1..*)── AgentLog        PK Id(int) · UserId · Message · Level · Timestamp
│
├─(1..*)──  BillingPayment      PK Id(long) · UserId · ChargedAtUtc · AmountCents
│                                            Currency · Status · StripePaymentIntentId
│                                            StripeInvoiceId · FailureReason
│
├─(0..1)──  JobPreferences      PK UserId (FK) · JobTitle · WorkspaceType
│                                            Countries · JobTypes · SearchMethods
│                                            CreatedAt · UpdatedAt
│
└─(1..*)──  Job                 PK Id(Guid) · UserId · Status · Title · Company
                                             Location · WorkspaceType · Url · Notes
                                             FoundAt · UpdatedAt

Every foreign key is ON DELETE CASCADE; deleting a UserSettings row removes the agent,
preferences, jobs, insights, logs and payment history for that user.
```

Relationship rules:

| Relationship | FK | Delete behavior |
|---|---|---|
| `UserSettings` → `AgentProfile` | `AgentProfile.UserId` | Cascade |
| `UserSettings` → `BillingPayment` | `BillingPayment.UserId` | Cascade |
| `UserSettings` → `JobPreferences` | `JobPreferences.UserId` | Cascade |
| `UserSettings` → `Job` | `Job.UserId` | Cascade |
| `AgentProfile` → `AgentInsight` | `AgentInsight.UserId` | Cascade |
| `AgentProfile` → `AgentLog` | `AgentLog.UserId` | Cascade |

Indexes exist on `AgentProfile.IsActive`, `AgentInsight.UserId/CapturedAt`, `Job.UserId/Status`,
`AgentLog.UserId/Timestamp`, `BillingPayment.UserId/ChargedAtUtc/Status`.

---

## 7. Solution structure

```
JobAgent/
├── HermesOrchestrator.sln
├── README.md
├── .env                        # environment template (do not commit real values)
├── hermes/
│   ├── SOUL.md                 # agent persona copied into every CLI profile
│   └── config.yaml             # Hermes CLI model/tool/terminal configuration
├── scripts/
│   ├── install-hermes.sh       # server bootstrap helper for the Hermes CLI
│   └── setup-db.sql            # LEGACY SQL Server script (runtime uses SQLite)
├── src/
│   ├── Hermes.Core/            # entities, interfaces, path constants
│   ├── Hermes.Infrastructure/  # EF Core, services, Hangfire jobs, process/filesystem
│   └── Hermes.Web/             # Blazor Server + API + SignalR + middleware
├── tests/                      # reserved (currently empty)
├── workspaces/                 # legacy folder; runtime root is hermesworkspaces/
│                               # under the app base directory
└── publish/HermesJobAgent/     # previously published artifacts (build output)
```

> `publish/` and the `tests/` folder contain no source of truth. All changes belong under `src/`,
> `hermes/`, and `scripts/`.

---

## 8. Technology stack

| Layer | Technology | Notes |
|---|---|---|
| Runtime | **.NET 10** (`net10.0`) | All three projects |
| UI | Blazor Server (interactive server components) | Bootstrap + Bootstrap Icons in `app.css` |
| API | ASP.NET Core controllers | JSON, attribute routing |
| Real-time | ASP.NET Core SignalR | `/hubs/agent` |
| ORM | EF Core 9.0.0 + EF Core SQLite | `AppDbContext`, generic repository |
| Scheduler | Hangfire 1.8.23 + Hangfire.Storage.SQLite 0.4.3 | dashboard at `/hangfire` |
| Payments | Stripe.net 47.0.0 | checkout, PaymentIntents, webhooks |
| LLM | OpenRouter (`/chat/completions`) | configurable model, default `openai/gpt-4o` |
| Search | Tavily Search API | `search_depth=advanced`, per-profile queries |
| Agent runtime | Hermes CLI (`hermes`) | child process, `--yolo -Q` |
| Database | SQLite | app DB + separate Hangfire DB |
| Auth | Cookie + optional Google/Facebook OAuth | `NoOp` default scheme |
| Email | `System.Net.Mail.SmtpClient` | support alerts |

---

## 9. Prerequisites

* **.NET 10 SDK** (`dotnet --version` should report 10.x)
* **Hermes CLI** available as `hermes` on `PATH` (or set `Hermes:ExecutablePath` to an absolute path)
* An **OpenRouter** API key
* A **Tavily** API key (recommended; without it the CLI fallback is used)
* **Stripe** account with a secret key (`sk_...`) and a webhook endpoint
* Optional: Google and/or Facebook OAuth apps, SMTP server for alerts
* Windows/Linux/macOS. `scripts/install-hermes.sh` is Linux/macOS only.

---

## 10. Quick start

```powershell
# 1. Restore
dotnet restore

# 2. Configure secrets (never commit real keys)
$env:OpenRouter__ApiKey   = "sk-or-..."
$env:Tavily__ApiKey       = "tvly-..."
$env:Stripe__SecretKey    = "sk_test_..."
$env:Stripe__WebhookSecret= "whsec_..."

# 3. Run from the web project (SQLite DBs are created automatically)
Set-Location src\Hermes.Web
dotnet run
```

The app listens on `https://localhost:5001` and `http://localhost:5000` (see
`Properties/launchSettings.json`).

First-run sequence:

1. `AppDbContext.Database.EnsureCreated()` creates the schema.
2. Idempotent bootstrap methods add any missing columns/tables (see section 12).
3. Hangfire starts, registers `billing-monthly`, and syncs all active agent schedules.
4. `WorkspaceCleanupService` starts its 30-minute sweep.
5. Navigating to `/` redirects to `/profile-creation` if no active agent exists.

Local development database files (`hermes.db`, `Hangfire.db`, `hangfire_jobs.db`,
`hermes_dev.db`) may exist in `src/Hermes.Web/`; they are runtime state, not source.

---

## 11. Configuration reference

Configuration is read from `appsettings.json`, `appsettings.{Environment}.json`, environment
variables, and user secrets. Use **double underscores** for nested keys in environment variables
(for example `Hermes__ExecutablePath`).

### Core sections

| Key | Purpose | Default / notes |
|---|---|---|
| `ConnectionStrings:DefaultConnection` | EF Core SQLite connection | `Data Source=hermes.db` |
| `ApiBaseAddress` | Base address for the UI's `api` HttpClient | `https://localhost:5001/` |
| `OpenRouter:ApiKey` | LLM key fallback | Prefer `OPENROUTER_API_KEY` |
| `OpenRouter:Model` | Default model for new profiles | `openai/gpt-4o` |
| `Tavily:ApiKey` | Search API key | Prefer `TAVILY_API_KEY` |
| `Stripe:SecretKey` | **Must** start with `sk_` | `pk_` values are rejected with a clear error |
| `Stripe:WebhookSecret` | Webhook signature verification | Optional (unverified parsing if absent) |
| `Stripe:PriceId` | Recurring Stripe price | Optional; inline price used otherwise |
| `Hermes:ExecutablePath` | CLI executable | `hermes` |
| `Authentication:Google:ClientId/ClientSecret` | Google OAuth | Feature disabled if empty |
| `Authentication:Facebook:AppId/AppSecret` | Facebook OAuth | `ClientId/ClientSecret` also accepted |
| `Alerting:To` | Alert recipient | `support@agenticplatform.one` |
| `Alerting:Smtp:Host/Port/Username/Password/From` | SMTP relay | Alerts are logged and skipped if host is empty |
| `GoogleAnalytics:MeasurementId` | GA tag in layout | `G-...` |
| `SearchProfiles:<Name>:Enabled/Priority/Domains/QuerySuffix/MaxResults` | Tavily search profiles | Multiple named profiles may be defined |

### Search profile example

```json
"SearchProfiles": {
  "WebJobs": {
    "Enabled": true,
    "Priority": 1,
    "Domains": [],
    "QuerySuffix": "\"hiring\" -site:linkedin.com/in -\"people also viewed\"",
    "MaxResults": 25
  }
}
```

`LoadSearchProfiles` rewrites `indeed.com` to a country-specific domain (e.g. `de.indeed.com`) and
replaces `site:indeed.com` inside `QuerySuffix`. Profiles run in ascending `Priority` order; results
are merged and deduplicated by URL.

### Reserved / not-yet-wired keys

The following keys appear in `appsettings.json` but are **not read by the current code**. Do not
rely on them:

| Key | Current reality |
|---|---|
| `Hermes:MaxConcurrentAgents` | Hard-coded to 20 (Hangfire `WorkerCount` and `ProcessRunner` semaphore) |
| `Hermes:DefaultTimeoutSeconds` | Hard-coded (300 s task, 120 s chat) |
| `Hermes:WorkspaceRoot` | Constant `hermesworkspaces` in `HermesPaths` |
| `Hermes:CleanupIntervalMinutes` | Hard-coded 30 minutes |
| `Hermes:MaxWorkspaceAgeHours` | Hard-coded 1 hour |
| `Hangfire:Username` / `Hangfire:Password` | Dashboard is local-requests-only; no login form |

---

## 12. Database & startup bootstrapping

There are **no EF migrations** for the application database. `Program.cs` calls
`EnsureCreated()` and then runs idempotent SQLite DDL to converge older databases:

| Bootstrap method | Adds |
|---|---|
| `EnsureLegacyUserSettingsColumns` | `GoogleId`, `GoogleProfileImageUrl`, `FacebookId`, `FacebookProfileImageUrl`, all billing columns, `Role`, and the `BillingPayments` table + indexes |
| `EnsureJobPreferencesTable` | `JobPreferences` |
| `EnsureJobsTable` | `Jobs` (+ `WorkspaceType` for existing tables) |
| `EnsureAgentLogsTable` | `AgentLogs` |
| `EnsureAgentProfileColumns` | `LastTavilySearchUtc` |

Billing migration also raises legacy `BillingAmountCents` values below 1990 to the current price.

Hangfire uses a **separate** SQLite database through `UseSQLiteStorage()`; it is independent of
`AppDbContext`.

> `scripts/setup-db.sql` targets **SQL Server** and is historical. The running application uses
> SQLite. Do not run it expecting the app to connect to SQL Server.

---

## 13. Hermes CLI integration

The CLI is invoked in two places, always through `ProcessRunner`:

| Use case | Command shape | Timeout |
|---|---|---|
| Scheduled/manual search | `hermes -p "{profile}" chat -q "Search for: {SearchParameters}. Save results to results.json" --yolo -Q` | 300 s |
| Interactive chat | `hermes -p "{profile}" chat -q "{message}" --yolo -Q` | 120 s |

* `{profile}` is the user's `Guid` **without dashes** (e.g. `3f2a...` ).
* The process runs with the hydrated workspace as `WorkingDirectory`.
* `PYTHONIOENCODING=utf-8`, `TERM=dumb` and `PROMPT_TOOLKIT_NO_CONSOLE=1` are injected.
* Output and error are captured asynchronously; a timeout kills the whole process tree.
* The CLI writes `results.json` inside the workspace, which the orchestrator parses into `Job`
  rows. Accepted shapes: `{ "jobs": [...] }`, `{ "results": [...] }`, `{ "items": [...] }`,
  `{ "listings": [...] }`, or a bare array. Field aliases (`title`/`name`/`job_title`,
  `company`/`employer`/`organization`, `url`/`link`/`apply_url`, …) are tolerated.

`hermes/config.yaml` controls the CLI itself (model, fallback model, toolsets, terminal backend,
compression, memory, security, approvals). The checked-in config points the CLI at an OpenRouter
model and enables the `hermes-cli` toolset.

---

## 14. API reference

All endpoints are JSON. Except where noted, they return `401 { "error": "Access denied." }` when
`UserAccessService` rejects the request.

### Agent orchestration — `/api/agentproxy`

| Method | Route | Body | Description |
|---|---|---|---|
| POST | `/register` | `RegisterAgentRequest` | Create `UserSettings` + `AgentProfile`, prepare workspace, register cron, trigger first search, set session cookie |
| POST | `/chat` | `{ userId, message }` | Hydrate → run CLI chat → dehydrate → return `{ response }` |
| POST | `/search-now` | `{ userId }` | Trigger the Hangfire recurring job immediately |
| POST | `/stop` | `{ userId }` | Mark inactive, remove recurring job, delete workspace |
| POST | `/toggle/{userId}` | `{ active }` | Start/stop an agent (re-registers or removes the job) |
| GET | `/status/{userId}` | — | `{ isActive, searchParameters, cronSchedule, lastError, updatedAt }` |

### Authentication — `/api/auth`

| Method | Route | Description |
|---|---|---|
| GET | `/google-login` | Starts Google OAuth (redirects to HTTPS first) |
| GET | `/google-callback` | Creates or resolves the user, sets cookie, redirects to `/dashboard` or `/landing` |
| GET | `/facebook-login` | Starts Facebook OAuth |
| GET | `/facebook-callback` | Same provisioning logic for Facebook |
| DELETE | `/user/{userId}` | Deletes the user and cascade-linked data |

### Jobs — `/api/jobs`

| Method | Route | Description |
|---|---|---|
| GET | `/{userId}` | Flat list of jobs |
| GET | `/{userId}/kanban` | `{ found, applied, interview, offer }` |
| POST | `/` | Create a job |
| PUT | `/{id}` | Update status/title/company/location/url/workspaceType/notes |
| DELETE | `/{id}` | Delete one job |
| POST | `/batch-delete` | `{ ids: [...] }` |

### Preferences — `/api/jobpreferences`

| Method | Route | Description |
|---|---|---|
| GET | `/{userId}` | `{ jobTitle, workspaceType, countries[], jobTypes[], searchMethods[] }` |
| POST | `/` | Upsert preferences and **reset the Tavily 24 h lock** |

### Billing — `/api/billing`

| Method | Route | Description |
|---|---|---|
| GET | `/user/{userId}` | Billing profile + `hasSuccessfulPayment` |
| GET | `/test-connection` | Validates the Stripe key shape and calls `BalanceService` |
| POST | `/create-checkout-session` | Creates a subscription Checkout session |
| POST | `/confirm-checkout` | Confirms the session, stores customer/payment method, records payment |
| POST | `/configure` | Manual billing configuration (admin/ops) |
| GET | `/history/{userId}?take=` | Payment history (1–200 rows) |
| POST | `/webhook` | Stripe webhook (raw body + `Stripe-Signature`) |
| POST | `/run-now` | Trigger `billing-monthly` immediately |
| GET | `/admin/overview?take=` | Summary + user list + recent payments |

### Admin & logs

| Method | Route | Description |
|---|---|---|
| GET | `/api/admin/stats?userId=` | Overview totals, per-user job stats, 7-day trend (admin only) |
| POST | `/api/admin/trigger-search/{userId}?authUserId=` | Force a search for any user (admin only) |
| GET | `/api/agentlog/{userId}?sinceId=` | Incremental terminal log rows |
| DELETE | `/api/agentlog/{userId}` | Clear logs for a user |

### Hangfire

| Route | Description |
|---|---|
| `/hangfire` | Dashboard, local requests only |

---

## 15. SignalR hub

**Endpoint:** `/hubs/agent`

Client → server:

| Method | Payload | Effect |
|---|---|---|
| `SubscribeToUser` | `userId: Guid` | Adds the connection to group `{userId}` |
| `UnsubscribeFromUser` | `userId: Guid` | Removes the connection from the group |

Server → client:

| Event | Payload | When |
|---|---|---|
| `NewInsight` | `{ id, summary, capturedAt, searchQuery }` | A search completed successfully |
| `TaskError` | `{ message }` | A scheduled search threw |

`SignalRNotificationService` is scoped and resolves `IHubContext<AgentHub>` per request/job.

---

## 16. Background processing

| Component | Type | Frequency | Responsibility |
|---|---|---|---|
| `HangfireSchedulerHost` | `IHostedService` | once at startup | Registers billing job and every active agent schedule |
| `SearchCronJob` | Hangfire recurring | per-profile cron (default 4 h) | Executes a search and pushes notifications |
| `BillingCronJob` | Hangfire recurring | daily | Calls `ProcessDueRecurringChargesAsync` |
| `WorkspaceCleanupService` | `BackgroundService` | every 30 min | Deletes workspaces older than 1 h |

Hangfire worker count is **20**; queues are `default` and `agent-tasks`. Recurring jobs are
registered by `HangfireSchedulerService` using IDs `agent-{userId}` and `billing-monthly`.

---

## 17. UI routes

| Route | Component | Access |
|---|---|---|
| `/` | `HomePage` | Public — redirects to `/chat` or `/profile-creation` |
| `/landing` | `LandingPage` | Public — job-preference wizard, saves prefs, triggers search |
| `/profile-creation` | `ProfileCreation` | Public — manual signup or social login |
| `/billing-setup` | `BillingSetup` | Public (paywall target) |
| `/dashboard` | `Dashboard` | Guarded — Kanban, config, live terminal, support |
| `/chat` | `ChatPage` | Admin-only (`?admin=1`) |
| `/settings` | `SettingsPage` | Guarded — `AgentSettings` component |
| `/privacy` | `Privacy` | Public |
| `/help` | `HelpPage` | Public |
| `/admin` | `AdminDashboard` | Admin |
| `/billing-admin` | `BillingAdmin` | Admin |
| `/hangfire` | Hangfire UI | Local requests only |

Shared components: `MainLayout` (nav + user lookup), `ChatPanel` (chat UI),
`AgentSettings` (agent toggle/persona). `InsightCard` and `StatusIndicator` are present but not
currently referenced by a page.

---

## 18. Security & access control

* **Session** — `hermes_user_id` cookie, `HttpOnly`, `SameSite=Lax`, 30-day expiry.
* **Ownership** — every user-scoped endpoint calls `CanAccessUserAsync`; admins (`Role == "admin"`)
  may access any user.
* **Paywall** — `BillingAccessGuardMiddleware` guards GET page requests (see 4.7).
* **OAuth** — external handlers are only registered when credentials exist; the default scheme is
  always `NoOp` to avoid surprise challenges.
* **Stripe** — the server rejects publishable keys (`pk_*`) in `Stripe:SecretKey` with an explicit
  error. Webhook signatures are verified when `Stripe:WebhookSecret` is configured.
* **Process isolation** — the CLI runs in the user's hydrated workspace with captured streams and a
  hard timeout.
* **Secrets** — `appsettings.json` and `appsettings.Development.json` ship with **empty**
  placeholder values for every credential (OpenRouter, Tavily, Stripe, OAuth, Hangfire password).
  Supply real values via environment variables (double-underscore keys such as
  `OpenRouter__ApiKey`), user secrets, or a vault. Empty credentials disable the dependent feature
  rather than failing at startup. Note that previously committed values remain in git history and
  must be treated as compromised and rotated.
* **Password hashing** — manual signup stores an unsalted SHA-256 hex digest. This is functional
  but weak; a key-derivation function (PBKDF2/Argon2) is recommended before production use.
* **Admin endpoints** — `AdminController` and the billing admin overview rely on the cookie role,
  with an explicit `userId`/`authUserId` fallback for bootstrap scenarios.

---

## 19. Observability & alerting

* **Structured logging** via `ILogger<T>`; `Hermes` namespace logs at `Debug`, Hangfire at
  `Information`, ASP.NET Core at `Warning` (see `appsettings.json`).
* **Agent activity terminal** — `AgentLog` rows (`info`, `action`, `result`, `error`) are written
  during searches and polled by the dashboard.
* **Failure capture** — `AgentProfile.LastError` stores the last orchestrator error and is
  surfaced through `/api/agentproxy/status/{userId}`.
* **Email alerts** — `AlertService` uses SMTP and silently skips when `Alerting:Smtp:Host` is
  empty. It is currently used for Tavily daily-limit notifications.
* **Hangfire dashboard** — job history, retries and failures are visible locally at `/hangfire`.

---

## 20. Deployment & scaling

Reference sizing for the "500 agent profiles" target:

| Resource | Recommendation |
|---|---|
| CPU | 8+ vCPU (Hermes CLI is the dominant cost) |
| RAM | 32 GB (20 concurrent CLI processes) |
| Storage | 500 GB NVMe (workspaces + logs + SQLite WAL) |
| Network | High egress for Tavily/OpenRouter and job-board fetching |

Deployment notes:

1. Publish with the provided profile: `dotnet publish src/Hermes.Web -c Release -p:PublishProfile=agenticplatform`
   (output is mirrored in `publish/HermesJobAgent/`).
2. Ensure `hermes` is on `PATH` for the service account and that `~/.hermes/profiles` is writable.
3. Persist `hermes.db`, `Hangfire.db`, and `hermesworkspaces/` on fast local disk.
4. Serve behind HTTPS. OAuth callbacks and Stripe webhooks require a stable public origin.
5. Configure a Stripe webhook pointing to `/api/billing/webhook` for
   `payment_intent.succeeded` and `payment_intent.payment_failed`.
6. Consider running Hangfire workers as a separate process/instance if the UI becomes
   unresponsive under load.

**SQLite scaling caveat:** both EF Core and Hangfire write to SQLite. WAL mode helps concurrent
reads, but a single-node database is the practical ceiling. For large multi-node deployments,
move both stores to a server database (SQL Server/PostgreSQL) and switch the provider.

---

## 21. Troubleshooting

| Symptom | Likely cause | Resolution |
|---|---|---|
| Redirect loop to `/billing-setup` | No succeeded payment, or `BillingStatus != active` | Complete checkout; verify a `BillingPayments` row with `Status = "succeeded"` exists |
| `Stripe:SecretKey` rejected | Using `pk_...` publishable key | Use the `sk_...` secret key |
| Searches always fall back to CLI | Tavily key missing, no `JobTitle`, or 24 h lock active | Set `Tavily:ApiKey`, save preferences (resets lock), or wait 24 h |
| `Hermes CLI exited with code 1` | Normal quiet-mode behavior | Ignore if stdout is non-empty; check `AgentProfile.LastError` otherwise |
| No jobs appear | Results JSON empty or unexpected shape | Inspect the insight `DataJson` and the workspace `results.json`; accepted shapes are listed in section 13 |
| Chat page redirects away | `/chat` requires `?admin=1` | Use the dashboard, or sign in as an admin |
| Hangfire dashboard unreachable | It allows local requests only | Access from the server itself or replace the authorization filter |
| Workspace disk fills up | Cleanup sweeper not running | Verify `WorkspaceCleanupService` logs; delete stale `hermesworkspaces/*` |
| OAuth login fails | Provider credentials missing/mismatched redirect URI | Set `Authentication:Google:*` / `Authentication:Facebook:*` and register `/signin-google` / `/signin-facebook` |
| Alerts not sent | SMTP host empty | Configure `Alerting:Smtp:*`; otherwise alerts are logged only |

---

## 22. Known limitations & roadmap

* `tests/` is empty — there is no automated test suite yet.
* `scripts/setup-db.sql` is legacy SQL Server DDL and does not match the SQLite runtime.
* Several `Hermes:*` configuration keys are documented but hard-coded (section 11).
* The dashboard consumes polling rather than the available SignalR push channel.
* `InsightCard` and `StatusIndicator` are unimplemented UI placeholders.
* Billing uses manual PaymentIntents for renewals in addition to Stripe subscriptions; the two
  paths should eventually be unified around subscription webhooks.
* Password hashing should be upgraded from SHA-256 to a memory-hard KDF.
* Application schema evolution relies on startup `ALTER TABLE` statements rather than migrations.

---

<p align="center">
  <sub>HermesOrchestrator · .NET 10 · Blazor Server · Hangfire · SQLite · Stripe · OpenRouter · Tavily</sub>
</p>
