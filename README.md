# Biała Lista Podatników VAT API (.NET 10 / Azure Container Apps)

Wysokowydajny, zoptymalizowany pod kątem minimalnego zużycia pamięci i CPU mikroserwis w **.NET 10 (ASP.NET Core Minimal API)**, kompatybilny z oficjalnym API Wykazu Podatników VAT Ministerstwa Finansów (MF): lokalną weryfikacją rachunków bankowych (**metody `check`** z automatycznym fallbackiem do MF) oraz strumieniowym proxy dla metod **`search`** i statusu VAT (**`api2/status`**).

Projekt został zaprojektowany z myślą o hostingu w środowisku bezserwerowym **Azure Container Apps** (plan Consumption: `0.5 vCPU`, `1.0 GiB RAM`, autoskalowanie `0..2`) oraz bezpośredniej integracji z systemami księgowo-finansowymi i ERP (np. Comarch, SAP, Enova365, Symfonia).

---

## 1. Kluczowe cechy i niezmienniki architektoniczne

* **Zero alokacji w pętli hashowania (Hot-Path Zero-Alloc):**
  Obliczanie do 5000 iteracji SHA-512 (`WhiteListHasher.ComputeFullHash` / `ComputeTruncatedHash`) używa buforów stosowych (`stackalloc byte[64]`, `stackalloc byte[128]`) i `SHA512.HashData`. Pętla hashowania nie tworzy obiektów na stercie GC.
* **Reprezentacja skrótów i wyszukiwanie binarne (`UInt128`):**
  Plik `.bin` indeksuje pierwsze 16 bajtów SHA-512 jako `UInt128` Big-Endian i używa `ReadOnlySpan<UInt128>.BinarySearch()`. Dokładne dopasowanie porównuje także pozostałe 48 bajtów z `.suffix.bin`; `.order.bin` mapuje posortowany indeks na suffix w kolejności źródłowej. Pełny rekord zajmuje 68 bajtów (16 + 48 + 4), czyli około 4,25 raza więcej niż sam indeks prefiksów. Parser uwzględnia sekcje podatników czynnych i zwolnionych.
* **Wyszukiwanie masek rachunków wirtualnych:**
  Maski rachunków wirtualnych są grupowane po 4-cyfrowym kodzie rozliczeniowym banku w `FrozenDictionary<uint, string[]>`. Sprawdzane są wyłącznie maski przypisane do danego banku, eliminując zbędne hashowanie.
* **Strumieniowe przetwarzanie pliku płaskiego:**
  Archiwa `.7z` z serwerów MF są rozpakowywane w locie (`SharpCompress 0.50.12`) i parsowane strumieniowo przez `Utf8JsonReader` na buforze 64 KB z `ArrayPool<byte>.Shared`.
* **Retencja 3 dni, Fallback i Proxy API MF:**
  Aplikacja utrzymuje indeks, sidecary i metadane dla 3 ostatnich dni wg strefy `Europe/Warsaw`. Dla starszej daty, niezaładowanego snapshotu albo weryfikacji po REGON `check` odpytuje oficjalne API MF i buforuje odpowiedź na 6 godzin. Odpowiedź fallbacku `check` jest ograniczona do 1 MiB; cache ma limit około 32 MiB. Trasy proxy `search` (wszystkie 6 wariantów MF) i `api2/status` przekazują odpowiedź strumieniowo bezpośrednio z MF bez limitu bufora 1 MiB.
* **Klucz klienta i limity:**
  Trasy `search` i WL2 `api2/status` wymagają klucza skonfigurowanego w `CLIENT_QUOTAS`, przekazanego w ścieżce (`/k/{apiKey}/...`) albo query (`?apiKey=...`). Dotychczasowe trasy `/api/check` również obsługują `/k/{apiKey}/...` i `?apiKey=...`, a bez klucza zachowują limit IP (20/dobę). Aplikacja ufa `X-Forwarded-For` tylko dla proxy/CIDR jawnie skonfigurowanych przez `TRUSTED_PROXY_IPS` lub `TRUSTED_PROXY_NETWORKS`.
* **Asynchroniczny audyt należytej staranności:**
  Weryfikacje i wywołania proxy trafiają do ograniczonego `Channel<AuditLogEntry>` i są zapisywane w tle do skonfigurowanego **Azure Table Storage** oraz opcjonalnego **Azure Blob Storage** (`.jsonl`). Zapis do kanału nie czeka na miejsce: przy pełnej kolejce wpis jest odrzucany, a licznik `auditDroppedEntryCount` pokazuje liczbę odrzuceń. Przy błędach Storage paczka jest ponawiana z rosnącą przerwą. Fallback `check` zachowuje osobno identyfikator MF, a proxy `search` / WL2 rejestruje nazwę operacji i status HTTP. Kolejka jest pamięciowa: nagłe zakończenie procesu może utracić niewysłane wpisy, a opróżnianie przy zamknięciu ma limit 15 sekund.

---

## 2. Diagram Architektury

```mermaid
flowchart TD
    Client["System ERP / Klient HTTP"] -->|"GET /k/{apiKey}/api/check|search/... lub /api2/status/..."| Ingress["Azure Container Apps Ingress (Envoy)"]
    Ingress -->|"X-Forwarded-For tylko z zaufanego proxy"| Kestrel["ASP.NET Core Kestrel (0.5 vCPU)"]

    subgraph Pipeline ["Pipeline Obsługi Zapytania"]
        Kestrel --> Limiter["Concurrency Limiter (check: 32, search/api2: 8) + ClientQuotaMiddleware"]
        Limiter -->|"Trasy /api/check/..."| PreFlight["Walidacja wstępna (NIP, REGON, NRB Modulo 97, data)"]
        PreFlight --> Manager{"MultiDayWhiteListManager (NIP i data w retencji 3 dni?)"}

        Manager -->|Tak: Lokalny plik binarny| Hasher["WhiteListHasher (5000 iteracji SHA-512 na stosie, 0 alokacji)"]
        Hasher --> BinSearch["Prefiks UInt128 (MemoryMappedFile + BinarySearch)"]
        BinSearch --> FullHash["Porównaj suffix 48 B SHA-512"]
        FullHash --> ExactMatch["Dokładne dopasowanie pełnego SHA-512"]
        ExactMatch -->|Trafienie| ResultFound["Wynik: accountAssigned = TAK"]
        ExactMatch -->|Brak trafienia| MaskMatch["VirtualAccountMaskMatcher (Maski banku w FrozenDictionary)"]
        MaskMatch --> ResultFinal["Wynik: TAK lub NIE"]

        Manager -->|Nie: Brak pliku, REGON lub data > 3 dni| Cache{"IMemoryCache"}
        Cache -->|Hit| CachedResp["Odpowiedź z Cache"]
        Cache -->|Miss| MfFallback["Oficjalne API MF (check + budżet 4500/5000)"]
        MfFallback --> CacheStore["Zapisz w IMemoryCache (TTL 6h)"]

        Limiter -->|"Trasy /api/search/... i /api2/status/..."| ProxyService["MfApiProxyService + MfApiRequestBudget (search: 90/100, WL2: 45000/50000)"]
        ProxyService --> MfProxyUpstream["Strumieniowe proxy do https://wykazpodatnikowvat.mf.gov.pl"]
    end

    ResultFound --> Audit["AuditLogChannelService (Channel<AuditLogEntry>)"]
    ResultFinal --> Audit
    CachedResp --> Audit
    CacheStore --> Audit
    MfProxyUpstream --> Audit

    subgraph Storage ["Asynchroniczny Zapis Audytu (BackgroundService)"]
        Audit -->|Paczki JSONL| AzureBlob["Azure Blob Storage (audit/RRRRMMDD/SHA256.jsonl)"]
        Audit -->|Transakcje wsadowe max 100| AzureTable["Azure Table Storage (whitelistAudit)"]
    end

    subgraph Sync ["Synchronizacja Plików Płaskich w Tle"]
        BlobCheck{"Azure Blob Storage (indeks + 2 sidecary + metadane?)"}
        BlobCheck -->|Tak| QuickLoad["Pobierz i zweryfikuj snapshot"]
        BlobCheck -->|Nie| MfDownload["Pobierz .7z z wykazpodatnikowvat.mf.gov.pl/plikplaski (~250 MB)"]
        MfDownload --> StreamParser["FlatFileStreamParser (SharpCompress + Utf8JsonReader)"]
        StreamParser --> UploadBlob["Zapisz indeks, sidecary i metadane do Azure Blob Storage"]
    end
```

---

## 3. Specyfikacja API

### 3.1. Weryfikacja po numerze NIP (`check`)

```http
GET /api/check/nip/{nip}/bank-account/{bankAccount}?date=YYYY-MM-DD
GET /k/{apiKey}/api/check/nip/{nip}/bank-account/{bankAccount}?date=YYYY-MM-DD
```

* **Parametry ścieżki:**
  - `apiKey` *(opcjonalny)* – identyfikator klienta zdefiniowany w konfiguracji (`appsettings.json` lub zmienna `CLIENT_QUOTAS`).
  - `nip` – 10-cyfrowy numer NIP (walidowany algorytmem sumy kontrolnej MF).
  - `bankAccount` – 26-cyfrowy numer rachunku bankowego w formacie NRB (bez liter `PL`, bez spacji; walidowany algorytmem Modulo 97).
* **Parametry query:**
  - `date` *(wymagany)* – data weryfikacji w formacie `YYYY-MM-DD`, zgodnie z kontraktem MF `check`.
  - `apiKey` *(opcjonalny)* – alternatywny sposób przekazania klucza klienta w query stringu (`?apiKey=...`).
  - `fallbackToNipOnly` *(opcjonalny, domyślnie `false`)* – dla lokalnego pliku płaskiego po braku trafienia dla rachunku i jego masek sprawdza dodatkowo skrót samego NIP-u. Działa na trasach NIP; nie zmienia odpowiedzi z fallbacku MF.

#### Przykłady żądań:
```bash
# 1. Sprawdzenie z limitem IP (date jest wymagane)
curl -X GET "http://localhost:8080/api/check/nip/5260250995/bank-account/02102010260000140201648043?date=2026-12-01"

# 2. Sprawdzenie na konkretną datę
curl -X GET "http://localhost:8080/api/check/nip/5260250995/bank-account/02102010260000140201648043?date=2026-10-14"

# 3. Z kluczem klienta w ścieżce URL (jeśli został skonfigurowany)
curl -X GET "http://localhost:8080/k/YOUR_CONFIGURED_KEY/api/check/nip/5260250995/bank-account/02102010260000140201648043?date=2026-12-01"

# 4. Z kluczem klienta w parametrze query
curl -X GET "http://localhost:8080/api/check/nip/5260250995/bank-account/02102010260000140201648043?apiKey=YOUR_CONFIGURED_KEY&date=2026-12-01"

# 5. Opcjonalne sprawdzenie skrótu samego NIP-u po braku trafienia dla rachunku
curl -X GET "http://localhost:8080/api/check/nip/5260250995/bank-account/02102010260000140201648043?fallbackToNipOnly=true&date=2026-12-01"
```

#### Przykład odpowiedzi (200 OK):
```json
{
  "result": {
    "accountAssigned": "TAK",
    "statusVat": "Czynny",
    "requestDateTime": "14-10-2026 19:30:15",
    "requestId": "La7b3c2e1f4094d128"
  }
}
```

* `accountAssigned`: `"TAK"` (rachunek figuruje na Białej Liście dla podatnika czynnego albo zwolnionego — zgodnie z API MF) lub `"NIE"` (brak powiązania).
* `statusVat` *(zwracane warunkowo dla lokalnego snapshotu)*: `"Czynny"` albo `"Zwolniony"`, analogicznie do `/api/search/nip/{nip}`, jeśli udało się dopasować skrót w sekcji `skrotyPodatnikowCzynnych` lub `skrotyPodatnikowZwolnionych`. Gdy statusu nie da się ustalić (brak dopasowania w lokalnym snapshocie albo odpowiedź pochodzi z fallbacku MF `check`), pole `statusVat` nie jest zwracane.
* `requestId` i `requestDateTime`: w odpowiedzi z fallbacku MF lub cache pochodzą bezpośrednio z MF. Dla lokalnego snapshotu są one domyślnie generowane lokalnie (`CHECK_INCLUDE_LOCAL_METADATA=true`: lokalny czas `requestDateTime` oraz lokalny `requestId` z prefiksem `L...`). Po ustawieniu `CHECK_INCLUDE_LOCAL_METADATA=false` lokalny snapshot pomija oba pola; identyfikator wpisu audytowego pozostaje wewnętrzny.

Gdy `fallbackToNipOnly=true` i odpowiedź pochodzi z lokalnego snapshotu, wynik zawiera dodatkowe pole `lookupMatch`:

```json
{
  "result": {
    "accountAssigned": "NIE",
    "lookupMatch": "NIP_ONLY",
    "statusVat": "Czynny",
    "requestDateTime": "14-10-2026 19:30:15",
    "requestId": "La7b3c2e1f4094d128"
  }
}
```

`lookupMatch` przyjmuje wartości `ACCOUNT` (podany rachunek lub jego maska), `NIP_ONLY` (NIP występuje w pliku bez rachunku) albo `NONE` (brak trafienia). Trafienie `NIP_ONLY` nie potwierdza przypisania podanego rachunku, więc `accountAssigned` pozostaje `NIE`. Jeśli lokalny snapshot nie jest dostępny, działa dotychczasowy fallback do MF i jego odpowiedź nie zawiera `lookupMatch`.

W audycie `check` lokalny snapshot i odpowiedź cache mają własne identyfikatory wpisów audytowych. Klient otrzymuje identyfikator MF w polu `requestId` przy odpowiedzi z MF lub cache, natomiast przy lokalnym snapshocie otrzymuje domyślnie lokalny identyfikator `L...` (chyba że wyłączono to przez `CHECK_INCLUDE_LOCAL_METADATA=false`).

---

### 3.2. Weryfikacja po numerze REGON (`check`)

```http
GET /api/check/regon/{regon}/bank-account/{bankAccount}?date=YYYY-MM-DD
GET /k/{apiKey}/api/check/regon/{regon}/bank-account/{bankAccount}?date=YYYY-MM-DD
```

* **Parametry ścieżki:**
  - `regon` – 9- lub 14-cyfrowy numer REGON podmiotu (walidowany wagami kontrolnymi).
  - Pozostałe parametry i format odpowiedzi identyczne jak dla NIP.
* **Uwaga dotycząca źródła danych:**
  - Plik płaski MF zawiera wyłącznie skróty dla numerów NIP, dlatego weryfikacja `check` po numerze **REGON** zawsze korzysta z fallbacku do oficjalnego API MF (z buforowaniem odpowiedzi przez 6 godzin w `IMemoryCache` oraz budżetem `check`).

#### Przykład żądania:
```bash
curl -X GET "http://localhost:8080/api/check/regon/012100784/bank-account/02102010260000140201648043?date=2026-10-14"
```

---

### 3.3. Wyszukiwanie (`search`) i status VAT (`api2/status`) przez API MF

Poniższe trasy przekazują żądanie bezpośrednio do oficjalnego API MF (plik płaski MF zawiera jednokierunkowe skróty SHA-512 dla metody `check` i nie pozwala na odtworzenie pełnych danych podmiotu dla `search`). Wszystkie 6 oficjalnych metod `search` wymaga daty; metoda statusu WL2 przyjmuje ją opcjonalnie. Każda trasa wymaga klucza z `CLIENT_QUOTAS` albo sekcji `ClientQuotas`; brak lub nieznany klucz kończy się HTTP `401`. Klucz można przekazać w prefiksie `/k/{apiKey}/` albo w query `?apiKey=...`. Błędne identyfikatory i daty są walidowane przez MF, dzięki czemu proxy zachowuje błędy dla poszczególnych pozycji listy.

| Metoda | Trasa | Parametry |
| :--- | :--- | :--- |
| Rachunek | `GET /api/search/bank-account/{bankAccount}` | NRB, wymagane `date` i klucz |
| Rachunki | `GET /api/search/bank-accounts/{bankAccounts}` | Maksymalnie 30 rachunków, `date` i klucz |
| NIP | `GET /api/search/nip/{nip}` | NIP, wymagane `date` i klucz |
| NIP-y | `GET /api/search/nips/{nips}` | Maksymalnie 30 NIP-ów, `date` i klucz |
| REGON | `GET /api/search/regon/{regon}` | REGON 9- lub 14-cyfrowy, `date` i klucz |
| REGON-y | `GET /api/search/regons/{regons}` | Maksymalnie 30 REGON-ów, `date` i klucz |
| Status VAT | `GET /api2/status/nip/{nip}` | NIP, opcjonalne `date` i klucz |

Przykłady:

```bash
# Zastąp YOUR_CONFIGURED_KEY kluczem skonfigurowanym w CLIENT_QUOTAS
curl "http://localhost:8080/api/search/nip/5260250995?date=2026-11-30&apiKey=YOUR_CONFIGURED_KEY"

# Lista rachunków (przecinek jest separatorem pozycji)
curl "http://localhost:8080/api/search/bank-accounts/94102010260000140201648043,61109010140000071219812874?date=2026-11-30&apiKey=YOUR_CONFIGURED_KEY"

# REGON z kluczem klienta w ścieżce
curl "http://localhost:8080/k/YOUR_CONFIGURED_KEY/api/search/regon/012584144?date=2026-11-30"

# Status VAT; klucz query jest używany lokalnie do limitowania
curl "http://localhost:8080/api2/status/nip/5260250995?apiKey=YOUR_CONFIGURED_KEY"
```

Klucz `apiKey` jest wymaganym poświadczeniem dostępu do metod `search` i WL2 status oraz wskazuje dzienny limit klienta. Musi dokładnie odpowiadać kluczowi skonfigurowanemu lokalnie i nie jest wysyłany do MF. Traktuj go jak sekret; ponieważ klient przekazuje go w URL, sprawdź konfigurację logowania ścieżek w proxy i nie zapisuj pełnych URL-i. Proxy przekazuje identyfikatory i daty do MF, a odpowiedź upstream przesyła strumieniowo z zachowaniem statusu HTTP, `Content-Type`, kodowania i treści `requestId`. Błędny format MIME lub błąd transportu przed wysłaniem treści zwraca `502`, a timeout — `504`. Jeśli zapis odpowiedzi rozpoczął się i strumień zostanie przerwany, połączenie klienta jest zamykane.

Wywołania wychodzące do MF korzystają z odrębnych dziennych budżetów `search`, `check` i WL2 status, według daty w strefie `Europe/Warsaw`. Fallback `check` zużywa budżet tylko przy rzeczywistym zapytaniu do MF; lokalne trafienie pliku binarnego i trafienie cache nie zużywają limitu. Domyślne wartości z zapasem to odpowiednio 90/100, 4500/5000 i 45000/50000 wywołań na dzień (konfiguracja/maksimum MF). Są to trzy osobne liczniki: limit `search` nie zmniejsza limitu `check`, więc dotychczasowe sprawdzanie NIP+IBAN zachowuje wyższy budżet. Nie ma wspólnego limitu 90 wywołań.

Jeżeli oficjalne MF zwróci HTTP `429` dla `search` lub `check`, aplikacja zapisuje współdzieloną blokadę tych dwóch kategorii do końca dnia `Europe/Warsaw`. Dzień blokady jest taki sam jak dzień zarezerwowanego limitu; replika ustawia też lokalną blokadę przed maksymalnie trzema próbami zapisu w Table Storage. Jest to bezpiecznik odrębny od liczników liczbowych i uwzględnia możliwość blokady obu metod po wyczerpaniu limitu u dostawcy. Blokada nie obejmuje WL2 status. Gdy `TABLE_STORAGE_URI` nie jest ustawione, liczniki i blokada działają w pamięci pojedynczej instancji. Gdy `TABLE_STORAGE_URI` jest skonfigurowane, błąd działania współdzielonego licznika blokuje wywołanie MF.

Limit czasu `MF_API_REQUEST_TIMEOUT_SECONDS` obejmuje także oczekiwanie na współdzielony licznik, wywołanie MF i odczyt body. W środowisku `Development` nagłówki `X-Forwarded-*` są ignorowane. Poza nim aplikacja przetwarza najwyżej jeden element `X-Forwarded-For`, ale tylko gdy bezpośredni adres proxy należy do jawnie zaufanych `TRUSTED_PROXY_IPS` lub `TRUSTED_PROXY_NETWORKS`. W ACA należy skonfigurować CIDR sieci, z której bezpośrednio łączy się ingress; nie ustawiaj sieci klienta końcowego jako zaufanego proxy.

API MF 1.6.2 nie udostępnia technicznej trasy wyszukiwania po nazwie podmiotu, więc nie ma jej w proxy.

### 3.4. Sondy diagnostyczne, gotowości i wersja (`/livez`, `/healthz`, `/version`)

```http
GET /livez
GET /healthz
GET /version?apiKey=YOUR_CONFIGURED_KEY
GET /k/{apiKey}/version
```

- **`/livez`** — lekka sonda liveness (zwraca **`200 OK`**, gdy serwer HTTP działa, niezależnie od załadowania plików płaskiej listy). Jest używana przez `HEALTHCHECK` w `Dockerfile` i `docker-compose.yml`, dzięki czemu kontener przyjmuje ruch (np. w trybie fallbacku MF) od razu po starcie.
- **`/healthz`** — sonda diagnostyczna i gotowości lokalnych danych, która zwraca **`200 OK` (Healthy)**, gdy co najmniej jeden snapshot jest załadowany, oraz **`503 Service Unavailable` (Starting)**, gdy lokalny zestaw danych nie jest jeszcze gotowy. Brak lokalnego snapshotu nie wyłącza endpointów API: `check` używa wtedy fallbacku MF, a trasy `search` i `api2/status` działają niezależnie od plików płaskich. Azure Container Apps domyślnie konfiguruje sondy TCP na porcie ingress, gdy nie zdefiniowano własnych sond; dlatego `/healthz` nie jest automatycznie używany jako readiness/liveness probe. Nie skonfiguruj go jako liveness probe, bo jego `503` w trakcie synchronizacji mógłby restartować działającą aplikację. [Dokumentacja sond ACA](https://learn.microsoft.com/en-us/azure/container-apps/health-probes).

- **`/version`** — zwraca aktualną wersję aplikacji z pliku `VERSION` w formacie JSON (`{"version":"1.1.0"}`). Wymaga skonfigurowanego klucza klienta z `CLIENT_QUOTAS` (przekazanego w `/k/{apiKey}/version` albo `?apiKey=...`); brak lub nieznany klucz zwraca `401 Unauthorized` (`API-KEY-REQUIRED`).

Odpowiedź `/healthz` zawiera też `memoryAllocatedMb` (zarządzana sterta .NET), `processWorkingSetMiB` (pamięć robocza procesu) oraz `containerMemoryCurrentMiB` i `containerMemoryLimitMiB` odczytane z cgroup, jeśli system je udostępnia. Dzięki temu da się obserwować zużycie wobec limitu całego kontenera 1 GiB. `auditDroppedEntryCount` oznacza wpisy odrzucone przy pełnej kolejce; `auditFailedStorageEntryCount` obejmuje wpisy bez potwierdzonego zapisu, także po wyczerpaniu ponowień błędnej paczki. Liczniki dotyczą bieżącej repliki i resetują się po jej restarcie.

```json
{
  "status": "Healthy",
  "loadedDates": ["20261014", "20261013", "20261012"],
  "memoryAllocatedMb": 24.51,
  "processWorkingSetMiB": 96.25,
  "containerMemoryCurrentMiB": 112.75,
  "containerMemoryLimitMiB": 1024,
  "auditDroppedEntryCount": 0,
  "auditFailedStorageEntryCount": 0,
  "machineTime": "2026-10-14T17:35:00.0000000Z"
}
```

---

### 3.5. Kody błędów

Format i kody błędów są zgodne ze specyfikacją techniczną Ministerstwa Finansów:

| Kod błędu | Status HTTP | Opis |
| :--- | :--- | :--- |
| `WL-101`–`WL-103`, `WL-118` | `400 Bad Request` | Brak daty, błędny format, data przyszła lub sprzed zakresu rejestru (starsza niż 5 lat / przed 2019-09-01). |
| `WL-104`–`WL-107` | `400 Bad Request` | Brak REGON-u, błędna długość, niedozwolone znaki lub suma kontrolna. |
| `WL-108`–`WL-111` | `400 Bad Request` | Brak NRB, błędna długość, niedozwolone znaki lub suma kontrolna. |
| `WL-112`–`WL-115` | `400 Bad Request` | Brak NIP-u, błędna długość, niedozwolone znaki lub suma kontrolna. |
| `WL-130` | `400 Bad Request` | Lista zawiera więcej niż 30 argumentów. |
| `API-KEY-REQUIRED` | `401 Unauthorized` | Trasa wymagająca klucza klienta (`search`, WL2 lub `/version`) otrzymała brakujący lub nieznany klucz. |
| `RATE-LIMIT` | `429 Too Many Requests` | Przekroczono dzienny limit zapytań dla danego klucza/IP albo limit współbieżności (32 równoległe zapytania dla `check`/pozostałych tras, 8 dla tras proxy `search` i `api2/status`). |
| `CLIENT-QUOTA-UNAVAILABLE` | `503 Service Unavailable` | Nie można bezpiecznie sprawdzić współdzielonego limitu skonfigurowanego klucza klienta. |
| `MF-INVALID-INPUT` | `400 Bad Request` | Niepoprawny kształt żądania proxy. Błędne identyfikatory i daty przekazywane są do MF. |
| `MF-API-QUOTA` | `429 Too Many Requests` | Wyczerpał się dzienny budżet odpowiedniej kategorii MF. |
| `MF-QUOTA-UNAVAILABLE` | `503 Service Unavailable` | Nie można bezpiecznie sprawdzić współdzielonego licznika wywołań MF. |
| `MF-TIMEOUT` | `504 Gateway Timeout` | Upłynął wspólny limit czasu rezerwacji budżetu i wywołania MF. |
| `MF-UPSTREAM-ERROR` | `502 Bad Gateway` | Błąd transportu albo nieobsługiwany typ MIME odpowiedzi upstream. |

---

## 4. Konfiguracja i zmienne środowiskowe

Konfiguracja aplikacji może być przekazywana przez plik `appsettings.json` lub bezpośrednio przez zmienne środowiskowe kontenera:

| Zmienna środowiskowa | Domyślna wartość | Opis |
| :--- | :--- | :--- |
| `MF_API_BASE_URL` | `https://wykazpodatnikowvat.mf.gov.pl/` | Bazowy adres hosta oficjalnego API MF dla check fallback i proxy pozostałych metod (bez końcowego `/api`). |
| `MF_FLAT_FILE_BASE_URL` | `https://wykazpodatnikowvat.mf.gov.pl/plikplaski/` | Bazowy adres pobierania codziennych archiwów `.7z` pliku płaskiego MF. |
| `CHECK_INCLUDE_LOCAL_METADATA` | `true` | Jeśli `true` (domyślnie), lokalna odpowiedź `check` zwraca także `requestDateTime` i lokalny `requestId` (`L...`). Ustaw `false`, aby je pominąć. |
| `CONSOLE_REQUEST_LOGGING` | `false` | Jeśli `true`, loguje żądania HTTP na `stdout` (np. Coolify Runtime Logs) ze statusem, czasem i IP klienta, pomijając `/livez` i `/healthz` oraz maskując `apiKey` w `/k/{apiKey}` i `?apiKey=`. |
| `MF_API_SEARCH_DAILY_REQUEST_LIMIT` | `90` | Dzienny limit metod `search`; zakres 1–100. |
| `MF_API_CHECK_DAILY_REQUEST_LIMIT` | `4500` | Dzienny limit fallbacku `check`; zakres 1–5000. |
| `MF_API_WL2_DAILY_REQUEST_LIMIT` | `45000` | Dzienny limit WL2 status; zakres 1–50000. |
| `MF_API_DAILY_REQUEST_LIMIT` | *(alias search)* | Alias `MF_API_SEARCH_DAILY_REQUEST_LIMIT`; nie ogranicza kategorii `check` ani WL2. Nowa nazwa ma pierwszeństwo, jeśli podano obie. |
| `MF_API_REQUEST_TIMEOUT_SECONDS` | `15` | Limit czasu rezerwacji budżetu i całego żądania MF, w tym odczytu body; zakres 1–120 sekund. Timeout zwraca `504`. |
| `MF_API_QUOTA_TABLE_NAME` | `mfapiquota` | Dedykowana tabela Azure Table Storage dla współdzielonego licznika MF. Nazwa: 3–63 znaki, litera na początku, dalej litery/cyfry. |
| `BLOB_STORAGE_URI` | *(brak)* | URI kontenera Azure Blob Storage z `.bin`, sidecarami `.suffix.bin` / `.order.bin`, metadanymi i logami audytu. |
| `TABLE_STORAGE_URI` | *(brak)* | Opcjonalne URI usługi Azure Table Storage do logów audytowych, wspólnego budżetu MF oraz dziennych limitów kluczy i IP. Bez wartości limity działają w pamięci procesu (tryb pojedynczej instancji), a audyt nie jest utrwalany w Table Storage. |
| `AUDIT_TABLE_NAME` | `whitelistAudit` | Nazwa tabeli w Table Storage. |
| `CLIENT_QUOTAS` | *(brak; wymagane dla nowych metod API i wdrożeń ACA)* | Skonfigurowane klucze i dzienne limity. Format: `klucz1:1000,klucz2:50000` (dozwolone są też `;` i `=`). |
| `TRUSTED_PROXY_IPS` | *(brak; zaufany jest loopback)* | Lista rozdzielonych przecinkami adresów IP bezpośrednich proxy, których nagłówki `X-Forwarded-*` są akceptowane. Wymagane przez skrypty wdrożenia ACA, jeśli nie ustawiono sieci. |
| `TRUSTED_PROXY_NETWORKS` | *(brak)* | Lista rozdzielonych przecinkami sieci CIDR bezpośrednich proxy, np. `10.20.0.0/16`. Wymagane przez skrypty wdrożenia ACA, jeśli nie ustawiono adresów IP. Zaufaj tylko zakresom, z których faktycznie łączy się ingress/proxy. |
| `DOTNET_GCHeapHardLimit` | `0x20000000` (512 MiB) | Limit sterty GC. Limit całej repliki ACA wynosi `1.0 GiB`; pozostała pamięć jest przeznaczona na runtime, mapowane pliki i pamięć natywną. |
| `TZ` | `Europe/Warsaw` | Strefa czasowa kontenera. |

### 4.1. Klucze klientów i limity dzienne

Wpis w `CLIENT_QUOTAS` przypisuje klucz klienta do dziennego limitu. Trasy `search` i WL2 status akceptują wyłącznie klucz z tej konfiguracji; brak lub nieznany klucz zwraca `401`. Stare trasy `/api/check` zachowują limit 20 zapytań na dobę po IP, jeśli klient nie poda skonfigurowanego klucza. Gdy skonfigurowano `TABLE_STORAGE_URI`, limity kluczy oraz limit IP dla starego `check` są atomowo zliczane według dnia `Europe/Warsaw` we wspólnej tabeli `MF_API_QUOTA_TABLE_NAME` (klucz przechowywany jako skrót), a awaria Table odrzuca żądanie odpowiedzią `503`. Bez `TABLE_STORAGE_URI` liczniki działają w pamięci pojedynczej instancji.

```bash
CLIENT_API_KEY=$(openssl rand -hex 32)
CLIENT_QUOTAS="${CLIENT_API_KEY}:5000"
```

przypisuje limit 5000 zapytań dziennie do losowego klucza klienta. Dla kolejnych klientów dodaj ich osobne, losowe klucze i limity, oddzielone przecinkiem lub średnikiem. Klucz i liczbę można rozdzielić dwukropkiem albo znakiem `=`. Przykład wywołania:

```bash
curl "https://<adres-api>/k/${CLIENT_API_KEY}/api/check/nip/5260250995/bank-account/02102010260000140201648043?date=$(date +%F)"
```

Limity można przekazać jako `CLIENT_QUOTAS` albo skonfigurować w sekcji `ClientQuotas`. Repozytorium i skrypty nie zawierają domyślnych kluczy; skonfiguruj własne, losowe wartości przed użyciem nowych metod API. W GitHub Actions zapisz `CLIENT_QUOTAS` jako sekret repozytorium. Zmienna środowiskowa nadpisuje limit o tej samej nazwie, a pozostałe wpisy z konfiguracji nadal obowiązują.

W Azure Container Apps można zmienić konfigurację istniejącej aplikacji poleceniem:

```bash
az containerapp update \
  --name ca-whitelist-api \
  --resource-group rg-whitelist-pl \
  --set-env-vars "CLIENT_QUOTAS=${CLIENT_QUOTAS}"
```

Użyj osobnego, trudnego do odgadnięcia klucza dla każdego klienta i udostępnij go tylko temu klientowi. Wartość musi być skonfigurowana, aby uzyskać dostęp do `search` i WL2 status. Klucz w URL może znaleźć się w logach pośredników, dlatego skonfiguruj ich redakcję lub wyłącz zapis pełnych ścieżek.

Do partycji klucza trafiają tylko wartości wpisane w `CLIENT_QUOTAS`; nieznany klucz na nowych trasach nie przechodzi do limitu IP, lecz dostaje `401`. Na starych trasach `/api/check` brak lub nieznany klucz korzysta z limitu IP. W ACA ustaw `TRUSTED_PROXY_IPS` lub `TRUSTED_PROXY_NETWORKS` dla bezpośredniego proxy ingressu.

---

## 5. Wdrożenie w Azure Container Apps

### 5.1. Wymagania dotyczące zasobów i bezpieczeństwa
* **vCPU:** `0.5`
* **RAM:** `1.0 GiB` na cały kontener każdej repliki (`az containerapp update --memory 1.0Gi`).
* **Skalowanie:** `0..2` replik (skalowanie do zera przy braku ruchu – zerowy koszt w nocy).
* **Tożsamość zarządzana (Managed Identity):**
  Aplikacja nie przechowuje kluczy dostępowych do Storage. Używa tożsamości `SystemAssigned` kontenera i biblioteki `Azure.Identity (DefaultAzureCredential)`. Wymagane role RBAC:
  - `Storage Blob Data Contributor` (odczyt/zapis cache `.bin` i logów `.jsonl`)
  - `Storage Table Data Contributor` (zapis audytu transakcji do Azure Tables)
* **Operator uruchamiający bootstrap:**
  Konto zalogowane w Azure CLI musi mieć uprawnienia do tworzenia zasobów i przypisań RBAC. Ponieważ skrypty tworzą kontener Blob i tabelę z `--auth-mode login`, operator potrzebuje także `Storage Blob Data Contributor` i `Storage Table Data Contributor` na koncie Storage. Te role operatora są odrębne od ról Managed Identity aplikacji.

---

### 5.2. Szybkie wdrożenie automatyczne (Skrypty wdrożeniowe)

W repozytorium przygotowano gotowe skrypty automatyzujące pełną procedurę wdrożenia (tworzenie grupy zasobów, Storage Account, Bloba `whitelist`, tabeli `whitelistAudit`, Container App oraz uprawnień RBAC dla Managed Identity):

#### Dla systemu Linux / macOS (Bash):
```bash
chmod +x scripts/deploy-azure.sh
./scripts/deploy-azure.sh
```
Opcjonalna parametryzacja:
```bash
CLIENT_API_KEY=$(openssl rand -hex 32)
CLIENT_QUOTAS="${CLIENT_API_KEY}:5000" \
RESOURCE_GROUP="rg-mojafirma-whitelist" \
LOCATION="polandcentral" \
CONTAINER_APP_NAME="ca-whitelist-api" \
STORAGE_ACCOUNT="stmojafirmabialalista" \
./scripts/deploy-azure.sh
```
Skrypt tworzy konto Azure Storage (Blob + Table), kontener `whitelist` i tabelę audytu, a następnie konfiguruje adresy URI oraz uprawnienia Managed Identity. Podaj `STORAGE_ACCOUNT`, aby ustalić nazwę tworzonego konta; pominięcie zmiennej powoduje wygenerowanie nazwy unikalnej. `CLIENT_QUOTAS` jest wymagane i nie ma domyślnych wartości.

Przed uruchomieniem ustaw `TRUSTED_PROXY_IPS` albo `TRUSTED_PROXY_NETWORKS` na adres lub CIDR bezpośredniego proxy ingressu ACA. Skrypt przekaże tę wartość do aplikacji i zakończy się komunikatem o wymaganej roli, jeśli konto operatora nie może utworzyć kontenera Blob lub tabeli.

Parametr `DEPLOY_MODE` wybiera sposób wdrożenia:
* `source` (domyślnie) – buduje i wdraża projekt ze źródeł przez `az containerapp up`.
* `image` – wdraża istniejący obraz z ACR lub Docker Hub. Obraz musi już być opublikowany.
* `build-image` – buduje obraz na podstawie `Dockerfile` przez `az acr build`, publikuje go w ACR i wdraża. Azure wykonuje budowanie w ACR, więc lokalny Docker nie jest wymagany.

Przykłady dla Bash:
```bash
# Gotowy obraz w istniejącym ACR
DEPLOY_MODE=image \
IMAGE="mojrejestr.azurecr.io/whitelist-api:v1.2.0" \
ACR_RESOURCE_GROUP="rg-rejestru" \
./scripts/deploy-azure.sh

# Zbudowanie, opublikowanie i wdrożenie nowego obrazu
DEPLOY_MODE=build-image \
ACR_NAME="mojrejestr" \
ACR_RESOURCE_GROUP="rg-rejestru" \
IMAGE_TAG="v1.2.0" \
./scripts/deploy-azure.sh

# Wdrożenie obrazu opublikowanego przez GitHub Actions na Docker Hub
DEPLOY_MODE=image \
IMAGE="docker.io/mojekonto/whitelist-api:sha-<commit>" \
./scripts/deploy-azure.sh
```

Odpowiedniki parametrów PowerShell to `-DeployMode image -Image "mojrejestr.azurecr.io/whitelist-api:v1.2.0" -AcrResourceGroup "rg-rejestru"` oraz `-DeployMode build-image -AcrName "mojrejestr" -AcrResourceGroup "rg-rejestru" -ImageTag "v1.2.0"`. Docker Hub można wdrożyć przez `-DeployMode image -Image "docker.io/mojekonto/whitelist-api:sha-<commit>"`. Przy `build-image` skrypt utworzy rejestr ACR w podanej grupie zasobów, jeśli jeszcze nie istnieje; jego nazwa musi być globalnie unikalna. Dla ACR skrypt nadaje dedykowanej Managed Identity rolę `AcrPull`; Docker Hub używa publicznego pulla albo podanych poświadczeń. `ACR_RESOURCE_GROUP` (`-AcrResourceGroup`) domyślnie przyjmuje wartość `RESOURCE_GROUP` (`-ResourceGroup`).

#### Budowanie i publikowanie na Docker Hub przez GitHub Actions
Workflow `.github/workflows/dockerhub-publish.yml` uruchamia się ręcznie przez `workflow_dispatch`; push do `main` ani utworzenie tagu nie uruchamia go automatycznie. Po ręcznym uruchomieniu buduje obraz z `Dockerfile` i publikuje go na Docker Hub. Dodaj w ustawieniach repozytorium GitHub sekrety `DOCKERHUB_USERNAME` oraz `DOCKERHUB_TOKEN` (token Docker Hub z prawem zapisu). Publikowane tagi obejmują wartość z pliku `VERSION` (oraz etykietę `org.opencontainers.image.version`), a w zależności od refa wybranego podczas uruchomienia powstają również `latest` i SHA commita na domyślnej gałęzi oraz tag wersji dla refa `v*`. Skrypty `scripts/deploy-azure.sh` i `scripts/deploy-azure.ps1` w trybie `build-image` także używają pliku `VERSION` jako domyślnej wartości `IMAGE_TAG` (gdy parametr nie został podany). Obraz budowany jest dla `linux/amd64`, zgodnie z hostowanym środowiskiem Azure Container Apps.

Po publikacji można uruchomić skrypt wdrożeniowy bez checkoutu projektu, podając jedynie opublikowany obraz oraz wymagane parametry Azure. Do publicznego repozytorium Docker Hub nie potrzeba credentiali. Dla prywatnego repozytorium ustaw `DOCKERHUB_USERNAME` i `DOCKERHUB_TOKEN` w środowisku uruchomienia skryptu albo użyj parametrów PowerShell `-DockerHubUsername` i `-DockerHubToken`; token nie jest wypisywany przez skrypt. Skrypt nadal potrzebuje Azure CLI (`az`) i zalogowanej subskrypcji.

#### Dla systemu Windows (PowerShell):
Skrypt `scripts/deploy-azure.ps1` działa w PowerShell 5.1 oraz PowerShell 7+:
```powershell
.\scripts\deploy-azure.ps1
```
Opcjonalna parametryzacja przez parametry polecenia:
```powershell
.\scripts\deploy-azure.ps1 `
    -ResourceGroup "rg-mojafirma-whitelist" `
    -Location "polandcentral" `
    -ContainerAppName "ca-whitelist-api" `
    -StorageAccount "stmojafirmabialalista" `
    -ClientQuotas "${clientApiKey}:5000"
```
Wygeneruj `clientApiKey` przed uruchomieniem: `$clientApiKey = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()`.
Parametr `-StorageAccount` ustala nazwę tworzonego konta Storage. Gdy go pominiesz, skrypt wygeneruje nazwę unikalną. Konto, kontener Blob i tabela audytu są tworzone automatycznie.

---

### 5.3. Wdrożenie krok po kroku (Azure CLI)

Jeśli wolisz wykonać poszczególne kroki ręcznie:

```bash
# 1. Zmienne
RESOURCE_GROUP="rg-whitelist-pl"
LOCATION="polandcentral"
CONTAINER_APP_NAME="ca-whitelist-api"
ENVIRONMENT_NAME="cae-whitelist-env"
STORAGE_ACCOUNT="stwhitelist$RANDOM"
CLIENT_API_KEY=$(openssl rand -hex 32)
CLIENT_QUOTAS="${CLIENT_API_KEY}:5000"

# 2. Grupa zasobów
az group create --name $RESOURCE_GROUP --location $LOCATION

# 3. Konto Azure Storage (Blob + Table)
az storage account create \
  --name $STORAGE_ACCOUNT \
  --resource-group $RESOURCE_GROUP \
  --location $LOCATION \
  --sku Standard_LRS \
  --kind StorageV2 \
  --allow-blob-public-access false

STORAGE_ID=$(az storage account show --name $STORAGE_ACCOUNT --resource-group $RESOURCE_GROUP --query id -o tsv)

az storage container create --name whitelist --account-name $STORAGE_ACCOUNT --auth-mode login
az storage table create --name whitelistAudit --account-name $STORAGE_ACCOUNT --auth-mode login

# 4. Środowisko Azure Container Apps
az containerapp env create \
  --name $ENVIRONMENT_NAME \
  --resource-group $RESOURCE_GROUP \
  --location $LOCATION

# 5. Utworzenie aplikacji z tożsamością Managed Identity
az containerapp create \
  --name $CONTAINER_APP_NAME \
  --resource-group $RESOURCE_GROUP \
  --environment $ENVIRONMENT_NAME \
  --source . \
  --target-port 8080 \
  --ingress external \
  --cpu 0.5 \
  --memory 1.0Gi \
  --min-replicas 0 \
  --max-replicas 2 \
  --system-assigned \
  --env-vars \
    BLOB_STORAGE_URI="https://${STORAGE_ACCOUNT}.blob.core.windows.net/whitelist" \
    TABLE_STORAGE_URI="https://${STORAGE_ACCOUNT}.table.core.windows.net/" \
    AUDIT_TABLE_NAME="whitelistAudit" \
    CLIENT_QUOTAS="${CLIENT_QUOTAS}" \
    TZ="Europe/Warsaw" \
    DOTNET_GCHeapHardLimit="0x20000000"

# 6. Nadanie uprawnień RBAC tożsamości kontenera
PRINCIPAL_ID=$(az containerapp identity show \
  --name $CONTAINER_APP_NAME \
  --resource-group $RESOURCE_GROUP \
  --query principalId -o tsv)

az role assignment create \
  --assignee $PRINCIPAL_ID \
  --role "Storage Blob Data Contributor" \
  --scope $STORAGE_ID

az role assignment create \
  --assignee $PRINCIPAL_ID \
  --role "Storage Table Data Contributor" \
  --scope $STORAGE_ID

# 7. Restart rewizji kontenera (aby załadował uprawnienia RBAC)
az containerapp revision restart \
  --name $CONTAINER_APP_NAME \
  --resource-group $RESOURCE_GROUP \
  --revision $(az containerapp show -n $CONTAINER_APP_NAME -g $RESOURCE_GROUP --query properties.latestRevisionName -o tsv)
```

---

### 5.4. Weryfikacja wdrożenia

1. **Pobranie adresu URL:**
   ```bash
   APP_URL=$(az containerapp show -n $CONTAINER_APP_NAME -g $RESOURCE_GROUP --query properties.configuration.ingress.fqdn -o tsv)
   echo "Adres API: https://${APP_URL}"
   ```

2. **Sonda gotowości:**
   ```bash
   curl -i "https://${APP_URL}/healthz"
   ```

3. **Weryfikacja rachunku bankowego (`check` po NIP):**
   ```bash
   curl -i "https://${APP_URL}/k/${CLIENT_API_KEY}/api/check/nip/5260250995/bank-account/02102010260000140201648043?date=$(date +%F)"
   ```

4. **Wyszukiwanie pełnych danych podmiotu (`search` po NIP):**
   ```bash
   curl -i "https://${APP_URL}/k/${CLIENT_API_KEY}/api/search/nip/5260250995?date=$(date +%F)"
   ```

---

### 5.5. Ciągła integracja i wdrożenie (CI/CD)
W katalogu `.github/workflows/` są trzy przepływy GitHub Actions:
- **`ci.yml`**: Uruchamia się przy Pull Requeście do `main`, pushu do `main` albo ręcznie. Przywraca pakiety, kompiluje projekt w konfiguracji `Release` i uruchamia testy xUnit z raportem pokrycia kodu.
- **`deploy.yml`**: Uruchamia się ręcznie przez `workflow_dispatch`. Loguje się do Azure przy użyciu tożsamości federacyjnej OIDC (`azure/login@v2`) i wdraża wybraną wersję do Azure Container Apps. Zakończenie CI nie uruchamia automatycznie wdrożenia. W ustawieniach repozytorium GitHub ustaw zmienne `TABLE_STORAGE_URI`, `CLIENT_QUOTAS` oraz `TRUSTED_PROXY_IPS` albo `TRUSTED_PROXY_NETWORKS`; opcjonalnie ustaw `BLOB_STORAGE_URI` i `AUDIT_TABLE_NAME`. Tożsamość zarządzana Container App musi mieć rolę `Storage Table Data Contributor` dla konta Storage oraz `Storage Blob Data Contributor`, jeśli ustawiono URI Blob. Pełny bootstrap przez `deploy-azure.sh` przypisuje role Managed Identity, a operator musi mieć role danych Storage i uprawnienie do przypisywania RBAC.
- **`dockerhub-publish.yml`**: Uruchamia się ręcznie przez `workflow_dispatch`; publikacja obrazu nie jest wyzwalana automatycznie przez push ani tag.

---

## 6. Uruchomienie lokalne i testy

### Wymagania:
* [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Uruchomienie testów jednostkowych:
```bash
dotnet test
```

### Uruchomienie serwera lokalnie:
```bash
dotnet run --project WhiteListApi.csproj
```
Dzięki profilowi w `Properties/launchSettings.json` aplikacja uruchamia się bezpośrednio pod adresem:
`http://localhost:8080`

> [!NOTE]
> Zaraz po uruchomieniu endpoint diagnostyczny `GET http://localhost:8080/healthz` zwraca status **HTTP 503 Service Unavailable** (`"status": "Starting"`). W tle usługa `WhiteListSyncBackgroundService` pobiera paczki `.7z` z MF i konwertuje je do lokalnych plików `.bin`. Po ukończeniu synchronizacji (zwykle kilkanaście–kilkadziesiąt sekund przy pierwszym pobraniu) status przechodzi w **HTTP 200 OK** (`"status": "Healthy"`).

### 6.1. Gdzie zapisywane są pliki lokalnie?

Podczas działania lokalnego pliki są przechowywane w dedykowanym katalogu tymczasowym systemu:
* **Linux:** `/tmp/whitelist_data/`
* **Windows:** `%TEMP%\whitelist_data\` (np. `C:\Users\<Użytkownik>\AppData\Local\Temp\whitelist_data\`)

W katalogu tym tworzone są:
* `{RRRRMMDD}.bin` – posortowane prefiksy 128-bitowe (`UInt128` Big-Endian), mapowane przez `MemoryMappedFile`.
* `{RRRRMMDD}.suffix.bin` – pozostałe 48 bajtów pełnego SHA-512 każdego wpisu w kolejności źródłowej.
* `{RRRRMMDD}.order.bin` – 4-bajtowe wartości łączące posortowane prefiksy z rekordami suffixów; 31 niższych bitów to indeks źródłowy, a bit znaku oznacza podatnika czynnego.
* `{RRRRMMDD}.meta.json` – metadane z wersją formatu, datą generowania, iteracjami, maskami i sumami SHA-512 wszystkich trzech plików indeksu.
* `{RRRRMMDD}.7z.tmp`, `{RRRRMMDD}.bin.tmp`, `{RRRRMMDD}.suffix.bin.tmp` i `{RRRRMMDD}.order.bin.tmp` – pliki tymczasowe tworzone podczas pobierania i strumieniowego parsowania, usuwane po wygenerowaniu snapshotu.

**Zasady retencji i usuwania:**
Aplikacja utrzymuje artefakty snapshotów dla **3 ostatnich dni** (dzisiaj, wczoraj, przedwczoraj wg strefy `Europe/Warsaw`). `MultiDayWhiteListManager.EnforceRetentionPolicy()` usuwa starsze załadowane snapshoty; dodatkowe sprzątanie po synchronizacji usuwa przeterminowane, także osierocone `.bin`, sidecary, `.meta.json` i `.blob-pending` niezależnie od ich wieku. Pliki tymczasowe pobierania, parsowania i sortowania (`.7z.tmp`, `.bin.tmp`, tymczasowe sidecary oraz `.bin.tmp.run.*.tmp`) mają osobną retencję **6 godzin**.

**W chmurze (Azure Container Apps):**
Jeśli skonfigurowano `BLOB_STORAGE_URI`, `.bin`, sidecary i `.meta.json` są automatycznie wysyłane do **Azure Blob Storage**. Kolejne uruchomienia pobierają cały zestaw i weryfikują jego sumy kontrolne przed rejestracją snapshotu.

### 6.2. Instalacja i aktualizacja na Debianie (systemd)

`scripts/deploy-linux.sh` publikuje aplikację bezpośrednio z checkoutu, instaluje ją jako usługę `systemd` i nie wymaga Azure Functions ani Dockera. Skrypt instaluje .NET SDK 10 z repozytorium Microsoft na Debianie 12/13 (`amd64` lub `arm64`), tworzy konto systemowe `bialalista` i publikuje każdą wersję w osobnym katalogu pod `/opt/bialalista/releases/`. Wymagane jest `CLIENT_QUOTAS` z co najmniej jednym kluczem i dodatnim limitem. Ustaw tę wartość w `/etc/bialalista/bialalista.env` przed instalacją; skrypt tworzy katalog konfiguracji i przykładowy plik, jeśli ich brakuje, po czym odmawia instalacji do czasu uzupełnienia `CLIENT_QUOTAS`.

```bash
sudo apt-get update
sudo apt-get install -y git
git clone https://github.com/tpython/BialaLista.git
cd BialaLista
sudo install -d -m 0750 /etc/bialalista
sudo nano /etc/bialalista/bialalista.env
# Dodaj CLIENT_QUOTAS=<losowy_klucz>:5000
# Opcjonalnie dla wielu replik / audytu Azure: TABLE_STORAGE_URI=https://<konto>.table.core.windows.net/
sudo ./scripts/deploy-linux.sh install
```

Aby wdrożyć nowszy kod, pobierz go do checkoutu i uruchom aktualizację:

```bash
git pull --ff-only
sudo ./scripts/deploy-linux.sh update
```

Skrypt przełącza dowiązanie `/opt/bialalista/current`, restartuje usługę i czeka na `GET /healthz` z odpowiedzią `200`. Jeśli nowa wersja nie stanie się gotowa w ciągu 15 minut, przywraca poprzedni release. Konfiguracja w `/etc/bialalista/bialalista.env` nie jest nadpisywana podczas aktualizacji; domyślnie Kestrel nasłuchuje lokalnie na `127.0.0.1:8080`, więc publiczny dostęp należy wystawić przez reverse proxy z TLS. Dane pobrane z MF trafiają pod `/var/lib/bialalista/tmp/whitelist_data/` i przetrwają restart systemu.

```bash
sudo systemctl status bialalista-api
sudo journalctl -u bialalista-api -f
```

W `/etc/bialalista/bialalista.env` można ustawić m.in. `CLIENT_QUOTAS`, `BLOB_STORAGE_URI`, `TABLE_STORAGE_URI` i zaufane IP lub CIDR reverse proxy (`TRUSTED_PROXY_IPS` / `TRUSTED_PROXY_NETWORKS`). Jeśli `TABLE_STORAGE_URI` nie jest ustawione, aplikacja działa w trybie pojedynczej instancji z licznikami w pamięci. Po skonfigurowaniu Azure Table/Blob poza Azure VM/ACA usługa `DefaultAzureCredential()` wymaga dodatkowo zmiennych Service Principal (`AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET`).

### 6.3. Instalacja w kontenerze LXC na Proxmox VE

Na hoście Proxmox VE (jako `root`) można uruchomić gotowy skrypt [`scripts/proxmox-lxc.sh`](scripts/proxmox-lxc.sh), który tworzy nieuprzywilejowany kontener LXC (Debian 12/13 z `nesting=1`), generuje klucz `CLIENT_QUOTAS`, uruchamia `scripts/deploy-linux.sh install` i dodaje polecenie `bialalista-update` wewnątrz kontenera:

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/tpython/BialaLista/main/scripts/proxmox-lxc.sh)"
```

Skrypt wspiera również tryb nieinteraktywny przez zmienne środowiskowe (np. `NONINTERACTIVE=1 CTID=120 NET_IP=192.168.1.50/24 GATEWAY=192.168.1.1 ./scripts/proxmox-lxc.sh`).

### Budowanie obrazu Docker i wdrożenie na Coolify (Docker Compose):
W repozytorium znajduje się gotowy plik [`docker-compose.yml`](docker-compose.yml) (przystosowany pod Coolify oraz samodzielny `docker compose`), który używa `Dockerfile`, montuje trwały wolumen `/data` dla plików `.bin` (`TMPDIR=/data`) i uruchamia aplikację w trybie `Production` bez wymogu Azure Table Storage.

```bash
APP_VERSION=$(tr -d '[:space:]' < VERSION)
docker build --build-arg "APP_VERSION=${APP_VERSION}" -t "whitelist-api:${APP_VERSION}" -t whitelist-api:latest .
CLIENT_API_KEY=$(openssl rand -hex 32)
docker run -p 8080:8080 -e CLIENT_QUOTAS="${CLIENT_API_KEY}:1000" "whitelist-api:${APP_VERSION}"
```
