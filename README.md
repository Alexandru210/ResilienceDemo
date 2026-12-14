# ResilienceDemo

Aplicație demo pentru cinci șabloane de reziliență în microservicii: **Timeout, Retry, Circuit Breaker, Bulkhead și Fallback**. Același flux de plasare a unei comenzi există în două variante:

- `/naive/...`: apeluri `HttpClient` fără nicio protecție
- `/resilient/...`: același cod, cu un pipeline de reziliență pe clienții HTTP

Tehnologii: .NET 10, ASP.NET Core Minimal APIs, Polly v8 prin `Microsoft.Extensions.Http.Resilience`, Docker Compose. Nu există bază de date: plățile sunt ținute în memorie, iar comenzile nu sunt salvate.

Descrierea implementării și rezultatele măsurate sunt în [DOCUMENTATIE.md](DOCUMENTATIE.md).

## Cum se rulează

Este nevoie doar de Docker Desktop pornit. Comenzile sunt pentru PowerShell, din folderul proiectului.

```powershell
docker compose up -d --build
```

| Serviciu | Adresă | Endpoint-uri |
|---|---|---|
| OrderService | http://localhost:8080 | `POST /naive/orders`, `GET /naive/catalog/{id}`, `POST /resilient/orders`, `GET /resilient/catalog/{id}` |
| PaymentService | http://localhost:8081 | `POST /payments`, `GET /admin/chaos`, `POST /admin/chaos` |
| CatalogService | http://localhost:8082 | `GET /products/{id}` (produsele 1, 2 și 3) |

Oprirea aplicației:

```powershell
docker compose down
```

### Testele

Au nevoie de .NET SDK 10 și durează 10–15 secunde, pentru că folosesc pauzele reale dintre reîncercări.

```powershell
dotnet test
```

### Generatorul de load

```powershell
docker compose run --rm load-generator
```

| Opțiune | Implicit | Semnificație |
|---|---|---|
| `--variant` | `both` | `naive`, `resilient` sau `both` (pe rând, întâi cea naivă) |
| `--orders` | `200` | utilizatori concurenți care plasează comenzi |
| `--catalog` | `20` | utilizatori concurenți care citesc doar catalogul |
| `--seconds` | `20` | durata pentru fiecare variantă |

Fiecare utilizator trimite o cerere, așteaptă răspunsul, face o pauză de o secundă și reia. Exemplu: `docker compose run --rm load-generator --variant naive --seconds 10`.

## Arhitectura

```mermaid
flowchart LR
    L[LoadGenerator] --> N["/naive"]
    L --> R["/resilient"]
    subgraph O[OrderService]
        N --> NP["buget comun<br/>100 de conexiuni"]
        R --> BP["pipeline plăți<br/>Bulkhead 50 + 10"]
        R --> BC["pipeline catalog<br/>Bulkhead 50 + 10"]
        BP --> RP["buget comun<br/>100 de conexiuni"]
        BC --> RP
    end
    NP --> P[PaymentService]
    NP --> C[CatalogService]
    RP --> P
    RP --> C
    A["POST /admin/chaos"] -.-> P
```

| Fișier | Conținut |
|---|---|
| [ResiliencePipelines.cs](src/OrderService/ResiliencePipelines.cs) | cele cinci șabloane, în ordinea în care le parcurge o cerere |
| [OrderEndpoints.cs](src/OrderService/OrderEndpoints.cs) | fluxul comenzii, comun ambelor variante |
| [SharedConnectionPoolHandler.cs](src/OrderService/SharedConnectionPoolHandler.cs) | bugetul comun de conexiuni |
| [PaymentService/Program.cs](src/PaymentService/Program.cs) | plata idempotentă și defectele injectate |
| [ResilienceTests.cs](tests/OrderService.Tests/ResilienceTests.cs) | testele de integrare |

### De ce există un buget comun de conexiuni

În explicația clasică a Bulkhead-ului, apelurile lente ocupă toate thread-urile, iar restul aplicației rămâne fără. În .NET, un apel `await` **nu ține un thread blocat** cât timp așteaptă răspunsul. În plus, `SocketsHttpHandler` are câte un pool de conexiuni separat pentru fiecare host. De aceea, într-un demo simplu, plățile lente nu ar afecta deloc catalogul.

În sistemele reale, problema apare prin altă resursă limitată și partajată: conexiunile unui egress proxy, porturile SNAT ale unui load balancer, un pool de conexiuni la baza de date sau memoria. Aplicația simulează o astfel de resursă printr-un `SemaphoreSlim` cu 100 de locuri, folosit de toate apelurile de ieșire.

Comparația este corectă, pentru că ambele variante au un buget de aceeași mărime. Diferența este că Bulkhead-ul îl împarte: cel mult 50 de conexiuni pentru plăți și cel mult 50 pentru catalog.

## Scenariul pentru demo live

**Înainte de prezentare:** pornește Docker Desktop și rulează `docker compose up -d --build` cu internet disponibil, pentru că prima construire descarcă imaginile .NET.

Folosește două terminale. În **terminalul 2** urmărești logurile (orele sunt în UTC):

```powershell
docker compose logs -f --tail 0 order-service
```

Comenzile următoare se dau în **terminalul 1**.

### Pasul 0: totul funcționează

```powershell
docker compose run --rm load-generator --seconds 10
```

**Ce se vede:** 0 erori, 0 fallback-uri, latențe de ordinul a 10–20 ms în ambele variante. Pipeline-ul nu costă nimic vizibil când sistemul este sănătos.

### Pasul 1: Retry și Fallback pe o singură comandă

PaymentService răspunde mereu cu 503:

```powershell
Invoke-RestMethod http://localhost:8081/admin/chaos -Method Post -ContentType 'application/json' -Body '{"latencyMs":0,"errorRate":1}'
```

Comanda naivă:

```powershell
Invoke-RestMethod http://localhost:8080/naive/orders -Method Post -ContentType 'application/json' -Body '{"productId":1,"quantity":1,"cardNumber":"4111111111111111"}'
```

**Ce se vede:** eroare 502, comanda este pierdută.

Comanda rezilientă:

```powershell
Invoke-RestMethod http://localhost:8080/resilient/orders -Method Post -ContentType 'application/json' -Body '{"productId":1,"quantity":1,"cardNumber":"4111111111111111"}'
```

**Ce se vede:** `PendingPayment` și `isFallback = True`. În loguri apar `RETRY 1/3`, `2/3`, `3/3`, apoi `FALLBACK`.

### Pasul 2: 20% erori trecătoare

```powershell
Invoke-RestMethod http://localhost:8081/admin/chaos -Method Post -ContentType 'application/json' -Body '{"latencyMs":0,"errorRate":0.2}'
```

```powershell
docker compose run --rm load-generator
```

**Ce se vede:** varianta naivă pierde aproximativ 20% din comenzi. Varianta rezilientă nu pierde niciuna și are doar câteva fallback-uri. Prețul este o latență p95 mai mare, din cauza pauzelor dintre reîncercări.

### Pasul 3: plăți lente (scena principală)

```powershell
Invoke-RestMethod http://localhost:8081/admin/chaos -Method Post -ContentType 'application/json' -Body '{"latencyMs":5000,"errorRate":0}'
```

```powershell
docker compose run --rm load-generator
```

**Ce se vede:**

- **naiv:** comenzile durează aproximativ 9 s, iar **catalogul ajunge la aproximativ 4 s, deși CatalogService este sănătos**
- **rezilient:** catalogul rămâne la aproximativ 15 ms, iar comenzile sunt acceptate imediat, toate ca `PendingPayment`
- **în loguri:** `BULKHEAD` în primele două secunde, apoi `CIRCUIT OPENED` și numai `FALLBACK` cu motivul `BrokenCircuitException`

Logurile curg repede. Doar tranzițiile circuitului se văd cu:

```powershell
docker compose logs order-service | Select-String -CaseSensitive CIRCUIT
```

După 15 secunde apare `CIRCUIT HALF-OPENED`, apoi din nou `CIRCUIT OPENED`: plățile sunt încă lente, deci apelul de probă eșuează și circuitul se redeschide.

### Pasul 4: revenirea

```powershell
Invoke-RestMethod http://localhost:8081/admin/chaos -Method Post -ContentType 'application/json' -Body '{"latencyMs":0,"errorRate":0}'
```

Așteaptă 15 secunde, apoi:

```powershell
docker compose run --rm load-generator --variant resilient --seconds 10
```

**Ce se vede:** în loguri `CIRCUIT HALF-OPENED`, apoi `CIRCUIT CLOSED`. Comenzile sunt din nou confirmate, cu cel mult câteva fallback-uri cât timp se face apelul de probă.

### Dacă ceva nu arată ca aici

- **Circuitul se deschide târziu.** Fereastra de 30 s conține încă succesele de la o rulare anterioară, deci rata de eșec este sub 50%. Folosește `--variant both` (implicit) sau așteaptă 30 de secunde.
- **Vrei să pornești de la zero.** `docker compose restart` șterge starea circuitului, plățile și setările de chaos.
- **Un port este ocupat.** Schimbă primul număr din `ports` în [docker-compose.yml](docker-compose.yml).
