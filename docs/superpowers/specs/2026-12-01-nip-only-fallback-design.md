# Projekt: opcjonalne wyszukiwanie skrótu samego NIP-u

**Data:** 2026-12-01  
**Status:** wdrożone lokalnie; kompilacja rozwiązania przeszła, testów nie uruchamiano zgodnie z zakresem.

## Cel

Umożliwić klientowi jawne włączenie dodatkowego sprawdzenia lokalnego pliku płaskiego MF dla podmiotu bez rachunku. Standardowe sprawdzenie rachunku pozostaje domyślnym i niezmienionym zachowaniem.

## Stan obecny

- Parser zapisuje skróty z obu sekcji pliku płaskiego bez rozróżniania, czy skrót powstał z NIP-u i rachunku, czy tylko z NIP-u.
- `WhiteListHasher.ComputeTruncatedHash` przyjmuje pusty fragment rachunku i wtedy wylicza skrót dla daty oraz NIP-u.
- Lokalny `CheckAccountAsync` sprawdza rachunek, a następnie maski rachunków wirtualnych. Publiczny handler wymaga poprawnego NRB.
- Gdy lokalny snapshot nie jest dostępny, `MultiDayWhiteListManager` używa dotychczasowego fallbacku MF dla rachunku.

## Rozważone podejścia

1. **Usunąć wymóg rachunku z istniejącej trasy.** Odrzucone: zmieniłoby standardowy kontrakt endpointu `check` i mogłoby zmienić znaczenie odpowiedzi dla dotychczasowych klientów.
2. **Opcjonalny fallback po samym NIP-ie — wybrane.** Zachowuje standardowe zachowanie, a klient może jawnie włączyć dodatkowe wyszukanie w lokalnym pliku.
3. **Dodać osobną trasę NIP-only.** Zachowałoby zgodność, ale nie realizowałoby żądanego sekwencyjnego sprawdzenia rachunku, a potem NIP-u.

## Zachowanie po zmianie

- Parametr query `fallbackToNipOnly` jest boolowski i domyślnie `false`.
- Przy braku parametru albo wartości `false` odpowiedź i ścieżka lokalna pozostają bez zmian.
- Przy `true` lokalne sprawdzenie NIP wykonuje kolejno: skrót podanego rachunku, maski rachunków wirtualnych, a dopiero po ich braku skrót daty i NIP-u bez rachunku.
- Gdy trafi skrót rachunku lub maski, `accountAssigned` ma wartość `TAK`. Gdy trafi wyłącznie skrót NIP-u, `accountAssigned` pozostaje `NIE`, ponieważ wynik nie potwierdza przypisania podanego rachunku.
- W wynikach z lokalnego snapshotu, przy włączonym parametrze, odpowiedź zawiera dodatkowe `lookupMatch`: `ACCOUNT`, `NIP_ONLY` albo `NONE`. `requestDateTime` i `requestId` zachowują dotychczasowe znaczenie.
- Parametr dotyczy lokalnego sprawdzania NIP-u. Nie zmienia endpointu REGON ani fallbacku MF, gdy snapshotu brakuje lub lokalne sprawdzenie kończy się błędem. W tych przypadkach odpowiedź pozostaje zgodna z dotychczasowym fallbackiem.

## Ograniczenia i wpływ

- Dodatkowe 5000 iteracji SHA-512 wykonuje się wyłącznie po braku trafienia dla rachunku i masek oraz tylko po jawnym włączeniu parametru.
- Obliczenia pozostają na stosie; format plików `.bin`, parser i mechanizm wyszukiwania `UInt128` nie wymagają zmian.
- Odpowiedź rozszerza się tylko dla wywołań z `fallbackToNipOnly=true`, które są obsłużone z lokalnego snapshotu. Dokumentacja API pokaże parametr i znaczenie `lookupMatch`.

## Kryteria akceptacji

- Bez parametru i z `fallbackToNipOnly=false` dotychczasowe trasy zwracają dotychczasowy kontrakt.
- Przy wartości `true` sprawdzanie rachunku i masek poprzedza sprawdzenie hasha NIP-only.
- Trafienie wyłącznie NIP-u nigdy nie zwraca `accountAssigned: "TAK"` i jest oznaczone jako `lookupMatch: "NIP_ONLY"`.
- NIP-only fallback nie jest wykonywany przy trafieniu rachunku ani przy wyłączonym parametrze.
- README opisuje parametr, wartości `lookupMatch` i ograniczenie do lokalnego snapshotu.

## Zakres zmian

`Program.cs`, `Services/MultiDayWhiteListManager.cs` oraz sekcja endpointu NIP w `README.md`. Bez zmian w parserze, hasherze, formacie `.bin`, endpointach MF ani tabeli audytu.
