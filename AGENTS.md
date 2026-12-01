# AGENTS.md - Wytyczne architektoniczne dla Coding Agenta

## 1. Cel projektu
Wysokowydajne API w .NET 10 (ASP.NET Core Minimal API) kompatybilne 1:1 z endpointami `check` Białej Listy Podatników VAT Ministerstwa Finansów (`/api/check/nip/{nip}/bank-account/{konto}` oraz `/api/check/regon/{regon}/bank-account/{konto}`).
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
   - Klienci (systemy ERP/FK) nie mogą wysyłać własnych nagłówków HTTP (np. `X-Api-Key`).
   - Identyfikacja klucza klienta dla Rate Limitera odbywa się przez prefiks w ścieżce URL (`/k/{apiKey}/api/check/...`), parametr query (`?apiKey=...`) lub fallback na adres IP.
5. **Niezawodność i Fallback do API MF:**
   - Utrzymujemy retencję lokalnego indeksu `.bin`, sidecarów `.suffix.bin` / `.order.bin` oraz metadanych dla **3 dni** (dzisiaj, wczoraj, przedwczoraj wg strefy `Europe/Warsaw`).
   - Jeśli klient pyta o datę starszą niż 3 dni, albo plik na bieżący dzień jest właśnie pobierany/przetwarzany w tle, API MUSI automatycznie odpytać oficjalny endpoint MF i zbuforować odpowiedź w `IMemoryCache`.

## 3. Standardy kodowania
- Język: C# 13 / .NET 10, Minimal API.
- Wszelkie operacje I/O (Blob Storage, Table Storage, HTTP) muszą być asynchroniczne i przyjmować `CancellationToken`.
- Logowanie audytowe (`requestId`) zapisuj przez `Channel<AuditLogEntry>` i asynchroniczne I/O w usłudze tła; ścieżka HTTP używa nieblokującego `TryWrite`, a odrzucenia przy pełnej kolejce zwiększają licznik diagnostyczny.
