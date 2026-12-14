# Șabloane de reziliență pentru microservicii

**Documentația aplicației ResilienceDemo**

- **Materia:** Ingineria aplicațiilor web, Tema B: Șabloane pentru microservicii
- **Student:** Murgasanu Constantin-Alexandru
- **Cod sursă:** <https://github.com/Alexandru210/ResilienceDemo>

## 1. Scopul aplicației

Într-o arhitectură cu microservicii, orice apel prin rețea poate eșua sau poate dura mult. Fără protecție, problema unui serviciu se propagă la cele care depind de el [1, 2]. Aplicația arată acest efect și modul în care îl limitează cinci șabloane: **Timeout, Retry, Circuit Breaker, Bulkhead și Fallback**.

Același flux, plasarea unei comenzi, este expus în două variante: `/naive`, cu apeluri HTTP simple, și `/resilient`, cu un pipeline de reziliență. Codul fluxului este comun; diferă doar configurarea clienților HTTP.

Tehnologii: .NET 10, ASP.NET Core Minimal APIs, Polly v8 prin `Microsoft.Extensions.Http.Resilience` [3], xUnit și Docker Compose.

## 2. Arhitectura

```mermaid
flowchart LR
    L[LoadGenerator] --> O["OrderService<br/>/naive și /resilient"]
    O -->|"plată + Idempotency-Key"| P[PaymentService]
    O -->|"preț produs"| C["CatalogService<br/>mereu sănătos"]
    A["POST /admin/chaos<br/>latență, rată de erori"] -.-> P
```

- **OrderService** citește prețul din catalog, apoi cere autorizarea plății. Un endpoint separat citește doar catalogul și arată dacă plățile afectează apeluri fără legătură cu ele.
- **PaymentService** poate fi „stricat” live prin `/admin/chaos`. Două cereri cu același `Idempotency-Key` produc o singură plată. Latența se aplică după procesare, ceea ce simulează cazul în care plata a reușit, dar răspunsul s-a pierdut.
- **CatalogService** răspunde constant în aproximativ 10 ms.

**Resursa comună.** În .NET, un apel asincron nu blochează un thread, iar conexiunile sunt grupate separat pe fiecare host. Plățile lente nu ar încetini deci catalogul de la sine. În practică, efectul apare printr-o resursă limitată și partajată, de exemplu un egress proxy sau porturile SNAT. Aplicația o simulează printr-un buget de 100 de conexiuni de ieșire, de aceeași mărime în ambele variante.

## 3. Implementarea șabloanelor

În Polly, prima strategie adăugată este cea exterioară. O cerere către PaymentService parcurge:

**Fallback → Bulkhead → Timeout total → Retry → Circuit Breaker → Timeout per încercare → apel HTTP**

Catalogul are un pipeline propriu, cu aceleași valori, dar fără Fallback, deoarece nu există un înlocuitor rezonabil pentru un produs care nu a putut fi citit. Codul este în `src/OrderService/ResiliencePipelines.cs`; fragmentele de mai jos omit logarea.

### 3.1 Fallback

Dacă plata nu poate fi făcută acum, comanda este acceptată cu starea `PendingPayment` și `isFallback = true` [4].

```csharp
pipeline.AddFallback(new FallbackStrategyOptions<HttpResponseMessage>
{
    ShouldHandle = args => ValueTask.FromResult(
        HttpClientResiliencePredicates.IsTransient(args.Outcome) ||
        args.Outcome.Exception is ExecutionRejectedException),
    FallbackAction = _ => Outcome.FromResultAsValueTask(
        new HttpResponseMessage(HttpStatusCode.Accepted))
});
```

Se aplică doar erorilor tehnice: 5xx, timeout, circuit deschis, Bulkhead plin. Un răspuns 400 (card invalid) este un refuz definitiv, deci comanda este respinsă. Răspunsul de rezervă este creat local, fără alt apel în rețea, deoarece codul de fallback rulează rar, este greu de testat și poate eșua și el [5].

### 3.2 Bulkhead

Cel mult 50 de apeluri rulează simultan și 10 așteaptă; restul sunt respinse imediat [6]. Plățile și catalogul au limite separate, deci plățile pot ocupa cel mult jumătate din bugetul de conexiuni.

```csharp
pipeline.AddRateLimiter(new HttpRateLimiterStrategyOptions
{
    DefaultRateLimiterOptions = new ConcurrencyLimiterOptions
    {
        PermitLimit = 50,
        QueueLimit = 10
    }
});
```

### 3.3 Timeout

Există două limite: 10 s pentru întreaga operație, inclusiv pauzele dintre reîncercări, și 2 s pentru fiecare încercare.

```csharp
pipeline.AddTimeout(new HttpTimeoutStrategyOptions
{
    Timeout = TimeSpan.FromSeconds(10)
});
// ... Retry, Circuit Breaker ...
pipeline.AddTimeout(TimeSpan.FromSeconds(2));
```

Patru încercări de 2 s plus pauzele nominale (0,5 + 1 + 2 s) ar însemna 11,5 s. Când toate încercările expiră, limita totală o întrerupe de regulă pe ultima.

### 3.4 Retry

Erorile tranzitorii (5xx, 408, 429, erori de rețea, timeout per încercare) sunt reîncercate de cel mult trei ori [7]. Pauzele cresc exponențial, iar jitter-ul evită ca toți clienții să revină în același moment [8].

```csharp
pipeline.AddRetry(new HttpRetryStrategyOptions
{
    MaxRetryAttempts = 3,
    Delay = TimeSpan.FromMilliseconds(500),
    BackoffType = DelayBackoffType.Exponential,
    UseJitter = true
});
```

Reîncercarea unei plăți este sigură numai pentru că toate încercările trimit același `Idempotency-Key` [8].

### 3.5 Circuit Breaker

Dacă cel puțin jumătate din minimum 10 încercări eșuează în 30 s, circuitul se deschide pentru 15 s și apelurile eșuează imediat. Apoi, un singur apel de probă (HalfOpen) decide dacă se închide sau se redeschide [9, 10].

```csharp
pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
{
    FailureRatio = 0.5,
    MinimumThroughput = 10,
    SamplingDuration = TimeSpan.FromSeconds(30),
    BreakDuration = TimeSpan.FromSeconds(15)
});
```

Fiind în interiorul Retry-ului, numără încercările, nu comenzile. Un circuit deschis nu este considerat eroare tranzitorie, deci oprește și reîncercările.

## 4. Scenariul demo

Aplicația pornește cu `docker compose up -d --build` și are nevoie doar de Docker Desktop. Comenzile pentru fiecare pas sunt în `README.md`.

| Pas | Setare PaymentService | Ce demonstrează |
|---|---|---|
| 0 | sănătos | ambele variante se comportă la fel |
| 1 | 100% erori, o singură comandă | Retry de trei ori, apoi Fallback |
| 2 | 20% erori | Retry ascunde erorile trecătoare |
| 3 | latență 5 s | Timeout, Bulkhead, Circuit Breaker și Fallback; catalogul este izolat |
| 4 | din nou sănătos | circuitul trece prin HalfOpen în Closed |

## 5. Rezultate măsurate

Măsurători din Docker Desktop, pe un laptop cu 12 procesoare logice: 200 de utilizatori concurenți pe comenzi și 20 pe catalog, câte 20 s pentru fiecare variantă (10 s în scenariul sănătos și la revenire). Latențele sunt în milisecunde.

| Scenariu | Variantă | Succes | Fallback | Erori | Comenzi p50 / p95 / max | Catalog p50 / p95 / max |
|---|---|---|---|---|---|---|
| Sănătos | naiv | 1982 | 0 | 0 | 12 / 15 / 196 | 12 / 14 / 35 |
| | rezilient | 1980 | 0 | 0 | 12 / 14 / 17 | 11 / 14 / 14 |
| 20% erori | naiv | 3151 | 0 | **805** | 12 / 14 / 56 | 11 / 14 / 15 |
| | rezilient | 3551 | 5 | **0** | 12 / 663 / 2805 | 11 / 13 / 14 |
| Latență 5 s | naiv | 500 | 0 | 0 | 9018 / 9579 / 9658 | **4039 / 4317 / 4543** |
| | rezilient | 0 | 3820 | 0 | 11 / 14 / 2697 | **11 / 14 / 27** |
| Revenire | rezilient | 1970 | 2 | 0 | 12 / 14 / 49 | 11 / 14 / 24 |

Coloanele Succes, Fallback și Erori se referă la comenzi; toate citirile din catalog au reușit.

- **Erori trecătoare:** Retry elimină pierderile, cu prețul unei latențe p95 mai mari.
- **Plăți lente:** în varianta naivă, catalogul ajunge de la 12 ms la peste 4 s, deși serviciul lui este sănătos. În varianta rezilientă rămâne neafectat.
- **Control:** aceeași latență de 5 s, cu un buget de 10.000 de conexiuni, lasă catalogul naiv la 12 ms (p50) și 16 ms (p95). Încetinirea provine deci din resursa comună.

**Testele de integrare** (xUnit) pornesc OrderService cu pipeline-ul real și verifică: reîncercarea pe 503 cu aceeași cheie, Fallback-ul, lipsa reîncercării pe 400, deschiderea circuitului după exact 10 încercări și izolarea prin Bulkhead.

## 6. Limitări

- **Reziliența nu repară plățile.** La latență de 5 s, comenzile sunt acceptate, dar niciuna nu este confirmată. Într-un sistem real, comenzile `PendingPayment` ar fi salvate și reluate de un proces separat; aici, OrderService doar returnează starea comenzii, fără să o salveze.
- **O comandă `PendingPayment` poate avea plata deja făcută**, dacă s-a pierdut doar răspunsul. Reluarea trebuie să folosească aceeași cheie de idempotență.
- **Timpul petrecut în coada Bulkhead-ului nu intră în timeout-ul de 10 s**, deoarece Bulkhead-ul se află în exteriorul lui. O comandă din coadă poate dura mai mult de 10 s.
- **Circuitul reacționează mai lent după o perioadă sănătoasă**, cât timp succesele recente sunt încă în fereastra de 30 s.

## 7. Bibliografie

1. M. T. Nygard, *Release It!*, ed. a 2-a, Pragmatic Bookshelf, 2018.
2. C. Richardson, *Microservices Patterns*, Manning, 2018.
3. Microsoft Learn, *Build resilient HTTP apps*: <https://learn.microsoft.com/en-us/dotnet/core/resilience/http-resilience>
4. Polly, *Fallback resilience strategy*: <https://www.pollydocs.org/strategies/fallback.html>
5. J. Gabrielson, *Avoiding fallback in distributed systems*, Amazon Builders’ Library: <https://aws.amazon.com/builders-library/avoiding-fallback-in-distributed-systems/>
6. Microsoft, Azure Architecture Center, *Bulkhead pattern*: <https://learn.microsoft.com/en-us/azure/architecture/patterns/bulkhead>
7. Microsoft, Azure Architecture Center, *Retry pattern*: <https://learn.microsoft.com/en-us/azure/architecture/patterns/retry>
8. M. Brooker, *Timeouts, retries, and backoff with jitter*, Amazon Builders’ Library: <https://aws.amazon.com/builders-library/timeouts-retries-and-backoff-with-jitter/>
9. Microsoft, Azure Architecture Center, *Circuit Breaker pattern*: <https://learn.microsoft.com/en-us/azure/architecture/patterns/circuit-breaker>
10. Polly, *Circuit breaker resilience strategy*: <https://www.pollydocs.org/strategies/circuit-breaker.html>
