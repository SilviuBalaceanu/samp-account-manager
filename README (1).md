# SA-MP Account Manager

Aplicatie Windows (WPF, .NET 8) pentru conturi SA-MP multiple + client headless in Rust (fara GTA, fara grafica).
Server implicit: **B-Zone** `rpg.b-zone.ro:7777`.

## Interfata (v1.0.5+)
- Reconectarea automata e activa implicit; instalarile vechi sunt migrate o singura data la prima pornire.
- In Sessions, panoul de stat afiseaza ID SA-MP, nivel, respect (cu bara de progres) si gold; goldul se actualizeaza la fiecare /stats, deci butonul dedicat a fost eliminat.
- Stergerea unui cont se poate face direct din randul lui (butonul ✕), cu confirmare.
- In Finante poti adauga/sterge manual conturi; cele sterse nu mai reapar automat din loguri („Readuga toate" le readuce).
- In VPN / PIA poti elimina regiuni care nu functioneaza pe server (persistent), poti cauta regiuni si le poti readuga; lista e mai inalta si are buton de stergere pe fiecare rand.
- Pagina **Notite** (meniu lateral) permite notite libere cu titlu, text, pin si salvare automata in `data/notes.json`.
- **Backupul** include acum si `finance.json` si `notes.json`; restaurarea le reincarca pe ambele.
- Serverul plin e reconectabil prin optiunea „Reincearca si daca serverul e plin" (activata implicit).
- Logo modern (SVG/PNG/ICO) in interfata, bara de titlu si instalator.

## Structura
```
src/SampAccountManager.Models/    modele (cont, server, setari, stari, eveniment)
src/SampAccountManager.Core/      masina de stari a sesiunii + parser JSON Lines
src/SampAccountManager.Services/  stocare, DPAPI, backup, loguri, procese headless, sesiuni
src/SampAccountManager.WPF/       interfata (Dashboard, Accounts, Servers, Sessions, Settings, Logs)
src/SampAccountManager.Tests/     teste xUnit (regula "Online doar dupa spawn confirmat")
src/SampHeadlessClient/           client Rust, doar std (fara crate-uri externe)
data/ logs/ backups/              create langa aplicatie (sau in %LOCALAPPDATA%\SampAccountManager)
```

## Compilare
Local (Windows, cu .NET 8 SDK si Rust):
```
cd src\SampHeadlessClient && cargo test --release && cargo build --release
cd ..\.. 
dotnet publish src\SampAccountManager.WPF -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```
`samp_headless_client.exe` este copiat automat langa `SampAccountManager.exe`.
Prin GitHub: `.github/workflows/build.yml` ruleaza testele, compileaza ambele componente si publica artefactul `SampAccountManager-win-x64`.

## Instalare si auto-update

Instalarea e **per-user**, in `%LOCALAPPDATA%\SampAccountManager` (vezi `installer.iss`). La tag `v*`, CI-ul publica si un GitHub Release cu arhiva versionata + `checksums.txt`.

```
%LOCALAPPDATA%\SampAccountManager\
├── SampAccountManager.exe      launcher stabil (cere Administrator prin manifest)
├── current.txt                 versiunea curenta, ex. 1.3.0
├── versions\1.3.0\             aplicatia + clientul Rust + wintun.dll
├── data\  logs\  backups\  wireguard\   date comune, NU se ating la update
└── updates\                    download + staging pentru update
```

**De ce launcher separat:** pe Windows nu poti suprascrie un `.exe` care ruleaza. Launcherul nu se schimba niciodata: citeste `current.txt` si porneste `versions\<versiune>\SampAccountManager.App.exe` cu `--root <folder instalare>`. Update-ul inseamna: extragere folder nou + schimbarea lui `current.txt` (o singura operatie atomica). La pornire, versiunea veche se sterge.

**Fluxul update-ului** (`UpdateService` + Settings → Actualizari):
1. Verificare la 10 s dupa pornire, apoi la 6 h, sau butonul *Verifica acum*: `GET /releases/latest` pe acest repo, comparatia versiunii face `UpdateService.IsNewer`.
2. Descarca zip-ul + `checksums.txt`, verifica **SHA256** (refuza update-ul daca hash-ul nu se potriveste).
3. Dezarhiveaza in `updates\staging\<versiune>\`, verifica prezenta `SampAccountManager.App.exe` si `samp_headless_client.exe`.
4. `Apply()` muta staging-ul in `versions\<versiune>\`, scrie `current.txt`, apoi aplicatia se inchide curat (sesiuni + tuneluri demontate) si launcherul o reporneste.

Moduri in Settings: `Off` (nimic), `CheckOnly` (doar anunta; implicit), `AutoInstall` (descarca si reporneste automat, dar numai daca nu sunt sesiuni active). Update-ul e activ doar in instalare; build-ul portabil/dezvoltare nu are `current.txt`, deci nu verifica. Instalatorul cere privilegii minime, iar UAC-ul pentru Wintun apare o data la pornirea launcherului.

**Semnare:** CI-ul semneaza automat cele 3 executabile daca exista secretele `SIGNING_CERT_BASE64` (PFX in Base64) si `SIGNING_CERT_PASSWORD` in repository settings. Fara certificat, SmartScreen poate bloca launcherul descarcat; `checksums.txt` protejeaza doar integritatea arhivei, nu si originea. Pentru dezvoltare, `start.bat` porneste in continuare build-ul din `bin/`, fara launcher.

## Protocol WPF <-> Rust (JSON Lines)
Un proces Rust per sesiune, identificat prin `--session-id`. stdin: `{"cmd":"connect","host","port","nick","password"}`, `{"cmd":"disconnect"}`.
stdout, un eveniment pe linie: `{"sessionId","event","ts","data":{...}}`.
Evenimente: ClientStarted, Connecting, Connected, Joined, DialogShown, AuthenticationStarted, AuthenticationCompleted,
SpawnRequested, SpawnConfirmed, Online, PositionUpdate, ServerMessage, Log, ConnectionError, Disconnected.
Parola circula doar pe stdin si nu apare in niciun eveniment sau log (verificat in teste). Daca WPF se inchide, clientul vede EOF si iese.

## Cum se decide starea (fara simulari)
| Eveniment | Inseamna |
|---|---|
| Connected | serverul a acceptat handshake-ul RakNet |
| Joined | serverul a trimis RPC InitGame |
| AuthenticationStarted | am raspuns la un dialog cu camp de parola |
| AuthenticationCompleted | **dedus**: dupa raspuns, serverul a trimis SetSpawnInfo / TogglePlayerSpectating(0) |
| SpawnConfirmed | serverul a raspuns **explicit** la cererea noastra de spawn cu allow != 0 |
| Online | SpawnConfirmed + conexiune activa inca 5 s |

UI-ul accepta `Online` doar dupa `SpawnConfirmed` (testat). Pozitia X/Y/Z vine doar din pachetele serverului
(SetSpawnInfo / SetPlayerPos). Lumea virtuala nu este trimisa clientului de protocol -> afisata ca indisponibila.

## VPN per cont (PIA standard, regiuni — fara IP dedicat)
Fiecare cont poate avea asociat un **profil VPN** (o regiune PIA). PIA permite conexiuni simultane nelimitate pe un singur abonament, deci mai multe conturi pot sta online in acelasi timp, fiecare prin regiunea/IP-ul lui (IP **partajat**, nu dedicat — se poate schimba la reconectare).

**WireGuard for Windows NU mai e necesar.** Aplicatia implementeaza ea insasi protocolul WireGuard (X25519, BLAKE2s, ChaCha20-Poly1305, Noise_IKpsk2) si foloseste `wintun.dll` (copiat langa executabil). Nu se instaleaza servicii si nu se apeleaza `wireguard.exe`. Este in continuare nevoie de **Administrator** (driverul de retea Windows). Pe adaptor se dezactiveaza DAD (`dadtransmits=0`), altfel Windows lasa IP-ul in starea `Tentative` si refuza `bind()`-ul socketului UDP.

1. **Porneste aplicatia ca Administrator** (prin `start.bat`).
2. **Settings → PIA**: introdu username-ul si parola contului PIA (parola e stocata DPAPI), apoi *Testeaza autentificarea* si *Incarc regiuni*.
3. **VPN / PIA → Incarc regiuni PIA** → selecteaza regiunea dorita → *Creeaza profil din regiune*. Se poate importa si un `.conf` WireGuard de la alt provider.
4. **Accounts → Editeaza cont** si alege profilul PIA dorit. "Fara VPN" = iesire directa.
5. La CONNECT, aplicatia genereaza **chei X25519 proaspete**, apeleaza API-ul PIA `/addKey` pe serverul regiunii (cu certificatul CA pin-uit), construieste configul WireGuard, ridica tunelul prin Wintun si porneste clientul Rust cu `--bind-ip <IP-ul local al tunelului>`. Hostname-ul serverului SA-MP e rezolvat inainte de activarea tunelului (ca sa nu depinda de DNS-ul VPN-ului). Evenimentul `VpnBinding` din log confirma legatura.
6. Cand se deconecteaza ultima sesiune care foloseste profilul, tunelul e demontat. La inchiderea aplicatiei toate tunelurile sunt demontate.

**Rutare:** `AllowedIPs` e rescris automat la IP-ul/IP-urile serverului SA-MP (`/32`), nu `0.0.0.0/0`. Astfel mai multe tuneluri nu isi disputa ruta default a sistemului si fiecare primeste doar trafic catre serverele propriilor conturi. Configuratile importate sunt stocate criptat cu DPAPI; cele PIA se genereaza la fiecare conectare si nu se salveaza pe disk decat in fisierul temporar din `wireguard/` cat timp tunelul ruleaza.

Protocolul e cel din scriptul oficial [pia-foss/manual-connections](https://github.com/pia-foss/manual-connections): `/api/client/v2/token`, `serverlist.piaservers.net/vpninfo/servers/v6`, `/addKey:1337`. Nu se foloseste clientul PIA desktop si nu se atinge Dedicated IP.

## Limitari (importante)
1. **Netestat pe B-Zone.** Mediul de dezvoltare nu are acces UDP catre internet. Fluxul a fost verificat doar pe un server simulat scris de noi
   (2 teste de integrare) si pe unitati. Conectarea reala trebuie verificata de tine; eroarea exacta apare in log (ConnectionError cu cod).
2. **Prezenta permanenta pe harta nu este garantata.** Un client real trimite continuu pachete de sincronizare si raspunde la verificarile
   clientului impuse de server; unele servere deconecteaza clientii care nu o fac. Acest client **nu** falsifica GPCI, nu raspunde la
   verificari anti-cheat, nu emuleaza un client real si nu foloseste proxy. Campul GPCI din ClientJoin este trimis gol. Daca B-Zone
   respinge un client neoficial, vei vedea `ConnectionRejected`/deconectare in log; solutia compatibila este o autorizare explicita
   din partea administratorilor serverului pentru boti/clienti headless.
3. **Sincronizare minima**: dupa SpawnConfirmed clientul trimite la 500 ms pachetul standard de sincronizare pe jos (in picioare, nemiscat, la pozitia data de server). Nu exista miscare, tinta sau alte date inventate. Evenimentul `SyncStarted` marcheaza inceputul.
4. Autentificarea functioneaza pentru servere care cer parola intr-un dialog (stil parola); alte fluxuri de login nu sunt acoperite.
5. Interfata WPF a fost scrisa fara a putea fi compilata local (nu exista .NET in mediul de dezvoltare); prima compilare se face in CI.
6. Parolele sunt protejate cu DPAPI (utilizator Windows curent): backup-ul restaurat pe alt utilizator nu isi poate decripta parolele.
7. Textele ServerMessage sunt afisate ca Latin-1 (diacriticele pot aparea gresit).
8. Regulamentul serverelor poate interzice conturi AFK/boti; foloseste doar cu acordul administratorilor.
9. **VPN-ul nu a fost testat pe un server real PIA/B-Zone** (mediul de dezvoltare nu are UDP catre internet). Logica e acoperita de teste unitare (X25519 cu vectorii RFC 7748, parserul de configurare, legarea socketului), dar autentificarea PIA si `/addKey` trebuie verificate cu abonamentul tau. IP-ul de iesire e **partajat si dinamic** — PIA standard nu garanteaza acelasi IP intre reconectari. Daca vrei IP fix, iti trebuie Dedicated IP sau alt provider.
10. `wintun.dll` trebuie sa fie langa executabil (e inclus in proiect). Privilegiile de Administrator sunt obligatorii pentru crearea adaptorului de retea. Fara ele, aplicatia raporteaza eroarea in logul sesiunii si nu porneste clientul. PIA poate raspunde temporar cu HTTP 502 la autentificare — se reincearca la urmatorul CONNECT.
11. Configul WireGuard contine cheia privata: e pastrat DPAPI in `vpn-profiles.json`, dar fisierul temporar `wireguard/samvpn_*.conf` e plaintext cat timp tunelul ruleaza. Nu partaja directorul aplicatiei.

## Credite
Transportul RakNet/SA-MP (cifru, strat de fiabilitate, tabel de autentificare) este adaptat din
[Newmcpe/RakClient](https://github.com/Newmcpe/RakClient) (WTFPL), fara modulul de emulare a clientului. Vezi `LICENSE-WTFPL-RakClient`.
