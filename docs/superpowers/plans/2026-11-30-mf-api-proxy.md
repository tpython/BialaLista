# Proxy API MF — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (- [ ]) syntax for tracking.

**Goal:** Dodać proxy dla pełnego bieżącego katalogu metod API MF, zachowując istniejące lokalne check i kontrolując budżet wywołań MF osobno dla każdej kategorii limitu.

**Architecture:** Nowy serwis obsługuje zamknięty enum operacji search/status, waliduje wejście, rezerwuje dzienny budżet właściwej kategorii, a następnie przekazuje odpowiedź przez nazwany HttpClient MfApi po ograniczonym do 1 MiB odczycie i walidacji JSON. Jawne endpointy Minimal API udostępniają oficjalne ścieżki i warianty z prefiksem klienta; audyt pozostaje asynchroniczny przez Channel.

**Tech Stack:** .NET 10, C# 13, ASP.NET Core Minimal API, IHttpClientFactory, Azure.Data.Tables, xUnit.

**Spec:** [docs/superpowers/specs/2026-11-30-mf-api-proxy-design.md](../specs/2026-11-30-mf-api-proxy-design.md)

**Realizacja:** Implementacja i lokalna weryfikacja zakończone. Commitów nie utworzono, ponieważ `.git` jest zamontowany tylko do odczytu w tym środowisku. Nie wykonywano wywołań live do API MF ani Azure.

**Korekty po audycie:** domyślny host MF, deadline obejmujący rezerwację budżetu i body, HTTP 504 po timeout, ograniczona walidacja JSON, osobne liczniki `search`/`check`/WL2, bezpiecznik MF 429 dla `search`+`check`, współdzielone limity skonfigurowanych kluczy, unikalne lokalne ID audytu i ponawianie zapisu. Testów nie uruchamiano w ramach tych korekt. Nie wykonywano wywołań live do API MF ani Azure.

## Global Constraints

- Runtime: .NET 10, C# 13, ASP.NET Core Minimal API.
- Azure Container Apps: plan Consumption 0.5 vCPU, 1.0 GiB RAM, skalowanie 0..2.
- ServerGarbageCollection pozostaje false; ścieżka SHA-512 i formaty plików binarnych pozostają bez zmian.
- Klient API nie przekazuje klucza w nagłówku; identyfikacja używa /k/{apiKey}, ?apiKey=... albo IP.
- Wszystkie operacje HTTP i Table Storage są asynchroniczne i przyjmują CancellationToken.
- Audyt używa Channel<AuditLogEntry>; nie zapisuje body MF ani apiKey.
- Budżet obejmuje wszystkie żądania MF i rozdziela kategorie search (90/100), check (4500/5000) oraz WL2 (45000/50000) dla wartości domyślnej/maksimum MF.
- Proxy używa nowego hosta MF; limit czasu 15 sekund obejmuje rezerwację budżetu i ograniczony do 1 MiB odczyt odpowiedzi.
- MF HTTP 429 dla search/check ustawia wspólną blokadę tych dwóch kategorii do końca dnia w Polsce; WL2 i liczniki liczbowe pozostają niezależne.
- Nieznane apiKey wracają do partycji IP. `X-Forwarded-For` jest ograniczone do jednego elementu; w Development forwarded headers są wyłączone.
- Nowe trasy są jawnie dozwolone; klient nie wskazuje hosta ani dowolnej ścieżki upstream.

## Review Focus

- NIP/REGON/NRB z błędną sumą kontrolną i błędne daty są odrzucane; testy: `MfApiInputValidatorTests.Validate_RejectsMalformedListItem`, `Validate_RequiresExactSearchDate`, `MfApiProxyServiceTests.InvalidIdentifierReturns400WithoutBudgetOrUpstreamCall`.
- Lista zbiorcza odrzuca puste elementy i więcej niż 30 pozycji; testy: `MfApiInputValidatorTests.Validate_RejectsEmptyElementsAndEmptyLists`, `Validate_AcceptsListsFromOneThroughThirty`.
- apiKey i nieobsługiwane parametry query nie wyciekają do MF; testy: `MfApiProxyServiceTests.ForwardsAllowlistedOperation_AndOnlyDateQuery`, `MfApiProxyEndpointsTests.SupportsApiKeyPathAndConsumesQueryApiKeyLocally`.
- Odpowiedź MF JSON zachowuje status i body; HTML i awaria transportu dają bezpieczne 502, a skonfigurowany deadline 504. Dotychczasowe testy obejmują format, transport i anulowanie, ale bieżących poprawek nie weryfikowano testami.
- Anulowanie klienta i równoległe żądania dwóch instancji nie powodują retry ani przekroczenia limitu; testy: `MfApiProxyServiceTests.ClientCancellationIsPropagatedAndDoesNotRetry`, `MfApiRequestBudgetTests.ConcurrentReservationsAcrossInstances_StopAtConfiguredLimit`.

## Uzupełnienie po ponownym audycie — 2026-12-01

- [x] Skonfigurowane limity klienckie są zliczane atomowo w Azure Table wspólnej dla replik; wiersz przechowuje SHA-256 klucza. Bez Table limity pozostają lokalne, by zachować obsługę instalacji bez Storage.
- [x] Fallback `check` nadaje odrębny `RequestId` dla każdego wpisu audytu, a oryginalny identyfikator MF zapisuje jako `MfRequestId`.
- [x] Proxy i fallback ograniczają surowe oraz zdekompresowane body do 1 MiB, walidują pełny JSON i obsługiwane kodowanie. Sukces `check` wymaga obiektu `result` i `accountAssigned` równego `TAK` albo `NIE`.
- [x] Cache fallbacku ma limit około 32 MiB i zachowuje TTL 6h.
- [x] Blokada MF 429 korzysta z dnia Europe/Warsaw zapamiętanego przed rezerwacją limitu; replika ustawia lokalną blokadę przed maksymalnie trzema próbami zapisu wspólnego.
- [x] Zapis audytu ponawia całą paczkę trzy razy ze stabilną nazwą Blob i kluczami Table; trwałe błędy są zliczane i logowane. Brak trwałego outboxa pozostaje ograniczeniem.
- [x] Zbudować aplikację `/m:1` i sprawdzić `git diff --check`; build zakończony bez ostrzeżeń i błędów, diff czysty. Testów nie uruchamiano.

---

### Task 1: Wspólny dzienny budżet wywołań MF

**Files:**
- Create: Configuration/MfApiProxyOptions.cs
- Test: WhiteListApi.Tests/MfApiProxyOptionsTests.cs
- Create: Services/IMfApiRequestBudgetStore.cs
- Create: Services/IMfApiRequestBudget.cs
- Create: Services/AzureTableMfApiRequestBudgetStore.cs
- Create: Services/InMemoryMfApiRequestBudgetStore.cs
- Create: Services/UnavailableMfApiRequestBudgetStore.cs
- Create: Services/MfApiRequestBudget.cs
- Modify: Program.cs
- Modify: Services/MultiDayWhiteListManager.cs
- Test: WhiteListApi.Tests/MfApiRequestBudgetTests.cs
- Test: WhiteListApi.Tests/MultiDayWhiteListManagerTests.cs

**Interfaces:**
- Produces: IMfApiRequestBudgetStore.TryAcquireAsync(DateOnly day, MfApiRequestCategory category, int dailyLimit, CancellationToken ct) -> ValueTask<bool>.
- Produces: IMfApiRequestBudget.TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct) -> ValueTask<bool>, implemented by MfApiRequestBudget.
- Consumes: existing named HttpClient MfApi for every outbound request to the MF API.

- [x] **Step 1: Add budget regression tests**

Cover the limit boundary, Warsaw date rollover, concurrent reservations from two budget instances using one fake shared store, and store failure. Also verify the check fallback does not send HTTP if reservation fails.

Expected assertion:

```csharp
Assert.Equal(configuredLimit, granted.Count);
Assert.Equal(configuredLimit, store.CountFor(day));
```

- [x] **Step 2: Run focused tests and confirm they fail**

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MfApiRequestBudgetTests

Expected: FAIL because the budget/store types and check-fallback gate do not exist.

- [x] **Step 3: Implement options, shared counter store, and budget service**

Read MF_API_SEARCH_DAILY_REQUEST_LIMIT (default 90; max 100), MF_API_CHECK_DAILY_REQUEST_LIMIT (default 4500; max 5000), MF_API_WL2_DAILY_REQUEST_LIMIT (default 45000; max 50000), MF_API_REQUEST_TIMEOUT_SECONDS (default 15; max 120), and MF_API_QUOTA_TABLE_NAME (default mfapiquota; validate against ^[A-Za-z][A-Za-z0-9]{2,62}$). Keep MF_API_DAILY_REQUEST_LIMIT as a legacy alias for the search limit. Use TABLE_STORAGE_URI for a dedicated Azure Table. Implement atomic increments with ETags and conflict retries; partition by Europe/Warsaw service date and category. Use a fake shared store in unit tests and an in-memory implementation only for local/test configuration. A missing or unavailable shared production store fails closed for outbound MF requests.

- [x] **Step 4: Gate existing check fallback**

In MultiDayWhiteListManager, acquire budget only after local lookup and fallback-cache miss and immediately before the MF request. On exhausted budget, return HTTP 429 with code MF-API-QUOTA; on unavailable shared store, return HTTP 503 with code MF-QUOTA-UNAVAILABLE. Local binary hits and cache hits do not consume the upstream budget.

- [x] **Step 5: Run budget and manager tests**

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MfApiRequestBudgetTests

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MultiDayWhiteListManagerTests

Expected: PASS with nonzero discovered tests; simultaneous reservations never exceed the configured limit.

- [ ] **Step 6: Commit the tested budget slice**

Commit message: feat: add shared MF request budget

### Task 2: Walidacja i ograniczony rozmiarem serwis proxy

**Files:**
- Create: Core/MfApiInputValidator.cs
- Create: Services/MfApiProxyService.cs
- Create: Services/IAuditLogSink.cs
- Modify: Services/AuditLogChannelService.cs
- Test: WhiteListApi.Tests/MfApiInputValidatorTests.cs
- Test: WhiteListApi.Tests/MfApiProxyServiceTests.cs

**Interfaces:**
- Produces enum MfApiOperation: SearchBankAccount, SearchBankAccounts, SearchNip, SearchNips, SearchRegon, SearchRegons, StatusByNip.
- Produces MfApiInputValidator.Validate(MfApiOperation operation, IReadOnlyList<string> identifiers, string? date) -> MfApiValidationError?.
- Produces MfApiProxyService.ForwardAsync(HttpContext context, MfApiOperation operation, IReadOnlyList<string> identifiers, string? date, CancellationToken ct) -> Task.
- Consumes IMfApiRequestBudget from Task 1 and IAuditLogSink.Enqueue(AuditLogEntry entry).

- [x] **Step 1: Add validator tests**

Cover valid NIP, 9- and 14-digit REGON, NRB checksum, YYYY-MM-DD dates, optional date for status, comma-separated lists of 1 and 30 elements, malformed elements, and 31 elements. Assert malformed input returns a validation error and performs no HTTP call.

- [x] **Step 2: Run validator tests and confirm they fail**

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MfApiInputValidatorTests

Expected: FAIL because the validator is not implemented.

- [x] **Step 3: Implement validation and the fixed operation-to-path map**

Map enum values only to the seven official relative paths. Encode each identifier segment and join validated batch items with literal commas. Require date for the six search methods and allow it to be absent for StatusByNip. Do not accept a raw URL or path from the request.

- [x] **Step 4: Add proxy forwarding tests**

Use a fake HttpMessageHandler and fake audit sink. Verify exact upstream path, date forwarding, absence of apiKey and client headers, preservation of original JSON bytes/status/Content-Type/Content-Encoding after bounded validation, cancellation propagation, HTTP 504 for the configured deadline, and safe 502 mapping for transport, malformed JSON, unsupported content encoding, and oversized responses. Assert audit metadata contains no response body.

- [x] **Step 5: Implement forwarding and audit enqueue**

Use named HttpClient MfApi with HttpCompletionOption.ResponseHeadersRead. Reserve budget immediately before sending. Buffer no more than 1 MiB of raw and decoded response, validate a JSON object or array, then forward original bytes with the MF status, Content-Type and Content-Encoding. Propagate client cancellation; map the configured end-to-end deadline to HTTP 504 and transport/non-JSON failures to HTTP 502. Abort the client response if a failure occurs after sending starts. Generate a local requestId for the Channel audit entry and leave MF requestId untouched in the forwarded body. Make AuditLogChannelService implement IAuditLogSink; add operation/status fields without persisting body or API keys.

- [x] **Step 6: Run focused proxy tests**

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MfApiInputValidatorTests

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MfApiProxyServiceTests

Expected: PASS with nonzero discovered tests; all operations use only the fixed MF host and path catalog.

- [ ] **Step 7: Commit the tested proxy service slice**

Commit message: feat: add allowlisted MF API proxy service

### Task 3: Trasy Minimal API i integracja kluczy klienta

**Files:**
- Create: Endpoints/MfApiProxyEndpoints.cs
- Modify: Program.cs
- Modify: WhiteListApi.Tests/WhiteListApi.Tests.csproj
- Test: WhiteListApi.Tests/MfApiProxyEndpointsTests.cs

**Interfaces:**
- Produces: IEndpointRouteBuilder.MapMfApiProxyEndpoints().
- Consumes: MfApiProxyService, MfApiInputValidator, current ResolveClientKey, and existing key-in-path/query/IP limiter behavior.

- [x] **Step 1: Add route integration tests**

Add Microsoft.AspNetCore.TestHost at the version matching the .NET 10 target. Register fake proxy dependencies and assert each of the seven official methods maps to the expected operation and identifiers. Verify unprefixed and /k/{apiKey} routes, malformed input makes no upstream call, and ?apiKey= is consumed locally and not forwarded.

- [x] **Step 2: Run endpoint tests and confirm they fail**

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MfApiProxyEndpointsTests

Expected: FAIL because the endpoint mapper and routes do not exist.

- [x] **Step 3: Implement explicit route groups**

Map six /api/search/... routes and /api2/status/nip/{nip}, plus the corresponding /k/{apiKey} forms. Bind only supported query parameter date; leave apiKey local for rate-limit resolution. Return validation errors before calling the proxy service.

- [x] **Step 4: Register services and map endpoints**

Register options, quota store/budget and audit sink in Program.cs, then call app.MapMfApiProxyEndpoints(). Preserve the existing check routes and local NIP behavior.

- [x] **Step 5: Run endpoint and check regression tests**

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MfApiProxyEndpointsTests

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj --filter FullyQualifiedName~MultiDayWhiteListManagerTests

Expected: PASS; proxy routes call the fake upstream and local check hits do not.

- [ ] **Step 6: Commit the route slice**

Commit message: feat: expose MF search and status routes

### Task 4: Dokumentacja API i końcowa weryfikacja

**Files:**
- Modify: README.md
- Modify if needed: deployment configuration examples using TABLE_STORAGE_URI

**Interfaces:**
- Consumes: final route map, query contract, quota configuration, and error contract from Tasks 1–3.

- [x] **Step 1: Document methods and usage**

Add the seven new routes, key-in-path/query examples, required/optional date behavior, batch limit, search/status response distinction, per-category MF quotas, MF_API_* limit and timeout settings, MF_API_QUOTA_TABLE_NAME, and the lack of a technical name-search endpoint in API 1.6.2.

- [x] **Step 2: Run full tests and build**

Run: dotnet test WhiteListApi.Tests/WhiteListApi.Tests.csproj

Run: dotnet build WhiteListApi.csproj /m:1

Run: git diff --check

Expected: all discovered tests pass, the app builds without warnings/errors, and git diff --check is clean. Local verification does not prove live MF or Azure behavior.

- [x] **Step 3: Review deployment prerequisites**

Confirm production has TABLE_STORAGE_URI and managed-identity permissions for the dedicated quota table. Report unavailable live configuration as unverified and retain fail-closed behavior when the shared counter cannot be reached.

- [ ] **Step 4: Commit the completed feature**

Commit message: feat: proxy remaining MF whitelist API methods
