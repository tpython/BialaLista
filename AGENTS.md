# AGENTS.md - Wytyczne architektoniczne dla Coding Agenta

## 1. Cel projektu
Wysokowydajne API w .NET 10 (ASP.NET Core Minimal API) kompatybilne z oficjalnym API Wykazu Podatników VAT Ministerstwa Finansów (MF):
- metody `check` (`/api/check/nip/{nip}/bank-account/{bankAccount}` oraz `/api/check/regon/{regon}/bank-account/{bankAccount}`): lokalne sprawdzanie NIP na podstawie pliku płaskiego MF z automatycznym fallbackiem do MF (REGON, brak snapshotu, daty > 3 dni),
- metody `search` (`/api/search/bank-account/{bankAccount}`, `/api/search/bank-accounts/{bankAccounts}`, `/api/search/nip/{nip}`, `/api/search/nips/{nips}`, `/api/search/regon/{regon}`, `/api/search/regons/{regons}`): przezroczyste proxy strumieniowe do API MF,
- metoda statusu VAT WL2 (`/api2/status/nip/{nip}`): przezroczyste proxy strumieniowe do API MF.
Projekt jest zoptymalizowany pod kątem hostingu w **Azure Container Apps** (plan Consumption: `0.5 vCPU`, `1.0 GiB RAM`, skalowanie `0..2`).

## 2. Niezmienniki architektoniczne (NIE ŁAMAĆ!)
1. **Zero alokacji w gorącej ścieżce (Hot-Path Zero-Alloc):**
   - Wyliczanie maksymalnie 5000 iteracji SHA-512 (`WhiteListHasher.ComputeFullHash` / `ComputeTruncatedHash`) MUSI używać buforów stosowych (`stackalloc byte[64]`, `stackalloc byte[128]`) i `SHA512.HashData`; bez konwersji hex ani LINQ w pętli.
   - ZAKAZ używania `Convert.ToHexString()`, `Encoding.UTF8.GetBytes(string)` lub `Linq` wewnątrz pętli hashowania oraz podczas dopasowywania masek (`VirtualAccountMaskMatcher`).
2. **Reprezentacja danych i BinarySearch (`UInt128`):**
   - Indeks podstawowy zachowuje pierwsze 16 bajtów SHA-512 jako `UInt128` odczytany w porządku **Big-Endian** (`BinaryPrimitives.ReadUInt128BigEndian`), dzięki czemu `BinarySearch` ma kolejność zgodną z tekstowym hex.
   - Pełne dopasowanie MUSI porównać pozostałe 48 bajtów z sidecarem. `.suffix.bin` przechowuje suffixy w kolejności źródłowej, a `.order.bin` mapuje pozycje posortowanego indeksu na rekordy sidecara: najniższe 31 bitów to indeks źródłowy, bit znaku oznacza podatnika czynnego. Z sumami kontrolnymi zapisanymi w metadanych snapshotu.
   - Każdy wpis zajmuje 68 bajtów łącznie (`.bin` 16 + suffix 48 + mapa 4); nie zastępuj pełnego porównania samym prefiksem. Pliki są mapowane przez `MemoryMappedFile`; nie wprowadzaj bazy SQL/SQLite do wyszukiwania.
   - Parser musi uwzględniać skróty z obu sekcji MF: podatników czynnych i zwolnionych.
3. **Zarządzanie pamięcią RAM (Hard Limit 512 MB - 1 GiB):**
   - `ServerGarbageCollection` musi pozostać ustawione na `false` (Workstation GC).
   - Parsowanie pliku JSON z archiwum `.7z` (większego niż 1 GB po rozpakowaniu) odbywa się wyłącznie strumieniowo przez `Utf8JsonReader` na buforze 64 KB z `ArrayPool<byte>.Shared`.
4. **Brak nagłówków HTTP od klientów:**
   - Klienci (systemy ERP/FK) nie mogą wysyłać własnych nagłówków HTTP (np. `X-Api-Key`), a proxy MF (`MfApiProxyService`) nie przekazuje nagłówka `X-Api-Key` ani parametru `apiKey` dalej do MF.
   - Identyfikacja klucza klienta dla Rate Limitera odbywa się przez prefiks w ścieżce URL (`/k/{apiKey}/api/check/...`, `/k/{apiKey}/api/search/...`, `/k/{apiKey}/api2/status/...`) lub parametr query (`?apiKey=...`). Dla tras `check` brak skonfigurowanego klucza powoduje fallback na limit po IP (20/dobę), natomiast trasy `search` i `api2/status` (`ClientApiKeyRequiredMetadata`) wymagają skonfigurowanego klucza z `CLIENT_QUOTAS` (inaczej `401 API-KEY-REQUIRED`).
5. **Niezawodność, Fallback i Budżety API MF:**
   - Utrzymujemy retencję lokalnego indeksu `.bin`, sidecarów `.suffix.bin` / `.order.bin` oraz metadanych dla **3 dni** (dzisiaj, wczoraj, przedwczoraj wg strefy `Europe/Warsaw`).
   - Jeśli klient pyta w `check` o REGON (brak w pliku płaskim MF), o datę starszą niż 3 dni albo plik na bieżący dzień jest niedostępny, API automatycznie odpytuje oficjalny endpoint `check` MF i buforuje odpowiedź w `IMemoryCache`.
   - Zapytania wychodzące do MF (`search`, fallback `check`, `api2/status`) korzystają z osobnych dziennych budżetów (`IMfApiRequestBudget`) wg strefy `Europe/Warsaw` oraz współdzielonej blokady `search`/`check` po odpowiedzi HTTP `429` z MF.

## 3. Standardy kodowania
- Język: C# 13 / .NET 10, Minimal API.
- Wszelkie operacje I/O (Blob Storage, Table Storage, HTTP) muszą być asynchroniczne i przyjmować `CancellationToken`.
- Logowanie audytowe (`requestId`) zapisuj przez `Channel<AuditLogEntry>` (`IAuditLogSink.TryEnqueue`) i asynchroniczne I/O w usłudze tła; ścieżka HTTP używa nieblokującego `TryWrite`, a odrzucenia przy pełnej kolejce zwiększają licznik diagnostyczny.
