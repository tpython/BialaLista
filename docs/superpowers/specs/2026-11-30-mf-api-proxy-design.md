# Projekt: Proxy metod API Wykazu Podatników VAT MF

**Data:** 2026-11-30
**Status:** Zakres metod i kierunek proxy potwierdzone przez użytkownika; implementacja i lokalna weryfikacja wykonane zgodnie z planem.

**Aktualizacja po audycie:** nowy host API MF; deadline obejmuje budżet i odczyt body; odpowiedzi JSON są walidowane i ograniczone do 1 MiB; błąd po rozpoczęciu przesyłania body przerywa połączenie; limity liczbowe są rozdzielone, a MF HTTP 429 ma osobny bezpiecznik dla search/check. Skonfigurowane limity klienta korzystają z atomowego licznika w Azure Table, a fallback `check` rozdziela lokalny identyfikator audytu od `requestId` MF.

## Cel

Udostępnić przez BiałaLista API pełny techniczny zakres bieżącego API Wykazu Podatników VAT MF. Istniejące metody check zachowują optymalizację z plikiem płaskim; metody search i status VAT są przekazywane bezpośrednio do oficjalnego API MF.

## Stan obecny

- Program.cs rejestruje nazwany HttpClient MfApi z bazą MF_API_BASE_URL, domyślnie https://wykazpodatnikowvat.mf.gov.pl/, i timeoutem 15 sekund.
- Program.cs wystawia dwie metody check z trasą bez klucza oraz wariantem /k/{apiKey}.
- MultiDayWhiteListManager sprawdza NIP lokalnie, gdy ma właściwy snapshot; zapytania REGON i brakujące snapshoty trafiają do MF.
- Obecny limiter ma limity per klient/IP i limiter współbieżności procesu. ACA może uruchomić maksymalnie dwie repliki, więc limiter procesu sam nie egzekwuje wspólnego limitu MF.
- AuditLogChannelService zapisuje zdarzenia asynchronicznie przez Channel<AuditLogEntry>.

## Metody w zakresie

Katalog techniczny MF w wersji 1.6.2 wymienia poniższe metody. Pierwsze dwie są już obsługiwane przez projekt; pozostałe siedem będzie nowym proxy.

| Metoda MF | Parametry | Sposób obsługi w projekcie |
|---|---|---|
| GET /api/check/nip/{nip}/bank-account/{bank-account} | MF wymaga date; projekt dopuszcza brak i domyślnie używa bieżącej daty | Istniejąca trasa; NIP może być sprawdzony lokalnie, a fallback odpytuje MF |
| GET /api/check/regon/{regon}/bank-account/{bank-account} | MF wymaga date; projekt dopuszcza brak i domyślnie używa bieżącej daty | Istniejąca trasa; wywołanie MF |
| GET /api/search/bank-account/{bank-account} | Jeden rachunek, wymagane date | Nowe bezpośrednie proxy |
| GET /api/search/bank-accounts/{bank-accounts} | Lista rachunków rozdzielonych przecinkami, wymagane date | Nowe bezpośrednie proxy |
| GET /api/search/nip/{nip} | Jeden NIP, wymagane date | Nowe bezpośrednie proxy |
| GET /api/search/nips/{nips} | Lista NIP-ów rozdzielonych przecinkami, wymagane date | Nowe bezpośrednie proxy |
| GET /api/search/regon/{regon} | Jeden REGON, wymagane date | Nowe bezpośrednie proxy |
| GET /api/search/regons/{regons} | Lista REGON-ów rozdzielonych przecinkami, wymagane date | Nowe bezpośrednie proxy |
| GET /api2/status/nip/{nip} | Jeden NIP, opcjonalne date | Nowe bezpośrednie proxy |

Wszystkie metody search przyjmują date w formacie YYYY-MM-DD. Poradnik KAS podaje limit 100 zapytań dziennie i do 30 podmiotów w jednym zapytaniu. Dokumentacja metod jawnie wymienia limit 30 dla list rachunków i NIP-ów; dla pozostałych list przyjmujemy ogólny limit opisany przez KAS.

Dokumentacja ogólna KAS wspomina wyszukiwanie po fragmencie nazwy, ale bieżący katalog techniczny API 1.6.2 nie zawiera takiej trasy. Wyszukiwanie po nazwie pozostaje poza zakresem, dopóki MF nie wskaże technicznego endpointu.

Źródła: [oficjalny katalog API MF 1.6.2](https://wykazpodatnikowvat.mf.gov.pl/api2), [poradnik KAS: metody API i limity](https://www.gov.pl/web/kas/jak-korzystac-z-wykazu), [reguły nazw tabel Azure](https://learn.microsoft.com/en-us/rest/api/storageservices/understanding-the-table-service-data-model).

## Kontrakt tras projektu

- Nowe trasy zachowują ścieżki MF: /api/search/... oraz /api2/status/nip/{nip}.
- Każda nowa metoda ma wariant z prefiksem /k/{apiKey}. Klucz może też być podany jako ?apiKey=...; bez klucza limiter używa IP zgodnie z obecną konfiguracją.
- apiKey służy wyłącznie do limitowania po stronie BiałaLista i nigdy nie jest przekazywany do MF.
- Do MF przekazywane są wyłącznie parametry danej metody; klient nie może wskazać hosta ani dowolnej ścieżki proxy.
- Odpowiedź JSON zachowuje status HTTP, Content-Type i body MF, łącznie z requestId. Wynik nie jest mapowany do lokalnego DTO.

## Projektowana architektura

### Jawna lista metod i walidacja

Nowy MfApiProxyService mapuje zamknięty zestaw operacji na ścieżki MF. Endpointy przekazują typ operacji i zwalidowane identyfikatory. NIP, REGON, NRB, listy oraz daty są walidowane przed wywołaniem. Listy mają od 1 do 30 elementów. Niepoprawne wejście zwraca lokalny HTTP 400 bez żądania do MF.

Proxy korzysta z istniejącego nazwanego HttpClient MfApi. Wywołania są asynchroniczne i przyjmują CancellationToken. Odpowiedź jest wstępnie buforowana do limitu 1 MiB, rozpakowywana do walidacji gdy zawiera obsługiwane kodowanie i wysyłana w oryginalnej postaci po poprawnym parsowaniu JSON. Status, Content-Type, kodowanie i body MF pozostają zachowane; nagłówki wejściowe klienta nie są przekazywane do MF. Niepoprawny JSON, nieobsługiwane kodowanie, odpowiedź spoza obiektu/tablicy JSON lub przekroczenie rozmiaru daje HTTP 502. Deadline obejmuje rezerwację w Table Storage, wywołanie MF i odczyt body.

Nowe metody search/status nie buforują odpowiedzi, by zwracać świeże requestId MF. Istniejące lokalne check zachowuje dotychczasową ścieżkę NIP+IBAN; fallback sprawdza poprawność JSON-u, respektuje osobny budżet `check` i timeout obejmujący rezerwację.

### Budżet wywołań MF

Limit per klient nie wystarcza do ochrony limitu dostawcy. Osobny dzienny budżet obejmuje wszystkie rzeczywiste wywołania wychodzące MfApi: nowe proxy oraz fallback istniejących metod check. Lokalny check NIP i trafienie cache fallbacku nie zużywają budżetu.

Współdzielony licznik w dedykowanej tabeli Azure Table Storage używa klucza dnia w strefie Europe/Warsaw i aktualizacji warunkowej ETag dla równoległych instancji. Liczniki są rozdzielone po kategorii i przechowują osobne wartości dla `search`, `check` i WL2. Domyślne limity z zapasem wynoszą odpowiednio 90/100, 4500/5000 i 45000/50000 (wartość domyślna/maksimum dostawcy). Konfiguracja: MF_API_SEARCH_DAILY_REQUEST_LIMIT, MF_API_CHECK_DAILY_REQUEST_LIMIT i MF_API_WL2_DAILY_REQUEST_LIMIT. MF_API_DAILY_REQUEST_LIMIT pozostaje aliasem zgodności tylko dla `search`. W testach lokalnych używany jest współdzielony fake store. Brak lub awaria współdzielonego licznika blokuje outbound call fail-closed. Nazwa tabeli: MF_API_QUOTA_TABLE_NAME, domyślnie mfapiquota; konfiguracja musi spełniać regułę Azure Table Storage ^[A-Za-z][A-Za-z0-9]{2,62}$. URI usługi pochodzi z TABLE_STORAGE_URI.

Wyczerpanie właściwego budżetu zwraca HTTP 429 z kodem MF-API-QUOTA. Niedostępny licznik zwraca HTTP 503 z kodem MF-QUOTA-UNAVAILABLE. Budżet rezerwujemy bezpośrednio przed żądaniem HTTP; automatyczne ponowienia są wyłączone. Usługa zapamiętuje dzień Europe/Warsaw przy rezerwacji i używa go także przy zapisie blokady MF HTTP 429. Replika ustawia lokalną blokadę przed maksymalnie trzema próbami zapisu wspólnego. Jeżeli wszystkie próby zapisu markera zawiodą, inne repliki nie zobaczą nowej blokady, dopóki współdzielony storage jej nie przyjmie; to ograniczenie awarii samego zapisu markera. Odpowiedź HTTP 429 z MF dla `search` albo `check` ustawia dodatkowy, współdzielony bezpiecznik dla obu kategorii do końca zapamiętanego dnia. Jest to stan blokady, nie wspólny licznik: limity liczbowe pozostają oddzielne (90 dla search, 4500 dla check, 45000 dla WL2 w konfiguracji domyślnej). WL2 nie jest blokowane tym bezpiecznikiem.

Timeout proxy obejmuje oczekiwanie na licznik, wysłanie żądania i ograniczony odczyt body. Po rozpoczęciu odpowiedzi klienta błąd zapisu lub timeout zamyka połączenie, bo nie można już zastąpić częściowej odpowiedzi nowym statusem HTTP. Bufor jest ograniczony do 1 MiB na odpowiedź.

### Audyt i dane

- Zdarzenia nowych metod trafiają nieblokująco do istniejącego Channel<AuditLogEntry>.
- Audyt zapisuje lokalny unikalny requestId, operację, datę, identyfikator(y), źródło i status HTTP. W fallbacku `check` unikalny `RequestId` klucza Table identyfikuje każde żądanie, również cache hit; `MfRequestId` przechowuje identyfikator dostawcy, który pozostaje w niezmienionej odpowiedzi.
- Nie zapisujemy body odpowiedzi, adresów, danych reprezentantów ani klucza API klienta.
- Dla status bez podanej daty audyt używa bieżącej daty Europe/Warsaw.
- Enqueue jest nieblokujące. Jeśli kolejka o pojemności 20 000 wpisów jest pełna, licznik odrzuceń i log ostrzegawczy ujawniają utratę wpisów. Każda paczka jest ponawiana do trzech razy ze stabilną nazwą Blob i stabilnymi kluczami Table; trwałe niepowodzenie zwiększa `FailedStorageEntryCount` i jest logowane. Nie ma trwałego outboxa, więc wpisy mogą zostać utracone przy awarii storage trwającej po wszystkich próbach.

### Limity klienta i nagłówki proxy

- Tylko klucz obecny w `CLIENT_QUOTAS` otrzymuje osobną partycję i współdzielony atomowy licznik w tabeli `MF_API_QUOTA_TABLE_NAME`; wiersz klucza zawiera SHA-256 klucza. Brak lub nieznany klucz jest ograniczany po adresie IP. Bez Table limity skonfigurowanych kluczy i IP są pamięciowe, lokalne dla repliki, co zachowuje działanie lokalnego API, lecz nie gwarantuje wspólnego limitu przy wielu replikach.
- `apiKey` nie jest uwierzytelnieniem. Wdrożenie poza Development zakłada Azure Container Apps Ingress, `ForwardLimit=1` oraz brak bezpośredniego dostępu do kontenera. Middleware forwarded headers jest wyłączone w Development.
- Ruch klienta do kontenera musi przechodzić przez skonfigurowany ingress, który dopisuje rzeczywisty adres klienta po prawej stronie `X-Forwarded-For`.

### Weryfikacja odpowiedzi fallbacku check

- Fallback `check` odczytuje maksymalnie 1 MiB skompresowanego i zdekompresowanego body, parsuje JSON niezależnie od nagłówka Content-Type i dla sukcesu wymaga `result.accountAssigned` równego `TAK` albo `NIE`. Niepoprawny JSON, HTML oznaczony `application/json`, zły schemat sukcesu, nieobsługiwane kodowanie lub body ponad limit zwraca 502 i nie trafia do cache. Cache ma limit 32 MiB i TTL 6h.
- Odpowiedź HTTP 429 w check lub search uruchamia powyższy bezpiecznik przed przekazaniem body klientowi.

## Rozważone podejścia

1. **Jawne proxy 1:1 — rekomendowane i wybrane.** Zachowuje oficjalne ścieżki i body, ogranicza mapowanie oraz odpowiada zamiarowi użytkownika.
2. **Własna fasada DTO.** Normalizowałaby odpowiedzi, ale wymagałaby mapowania wszystkich pól i mogłaby rozjechać się z kontraktem MF. Nie jest wybrana.

## Kryteria akceptacji

- Dostępnych jest siedem nowych metod search/status z katalogu API MF 1.6.2.
- Działają trasy bez klucza, z prefiksem /k/{apiKey} oraz z apiKey w query; klucz nie trafia do MF.
- search wymaga poprawnej daty; status akceptuje brak daty. Listy obsługują 1–30 poprawnych elementów.
- Proxy nie używa pliku płaskiego ani cache i zachowuje JSON, status, typ treści i requestId MF.
- Wszystkie outbound calls do MF, wraz z fallbackiem check, respektują właściwy dla metody współdzielony budżet.
- Audyt nie zapisuje body odpowiedzi ani klucza klienta.
- Testy obejmują walidację, trasy, daty, błędy MF, anulowanie i współbieżny budżet.
- README opisuje nowe metody, klucze URL, limity i przykłady.

## Poza zakresem

- Endpoint wyszukiwania po nazwie bez technicznej trasy potwierdzonej przez MF.
- Zmiany hashowania, formatu plików binarnych lub parsera pliku płaskiego.
- Buforowanie odpowiedzi search/status.
- Dodawanie kluczy MF lub nagłówków klienta.
