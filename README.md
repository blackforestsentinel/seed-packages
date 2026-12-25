# Sentinel Seed – Code-Pakete

Code-Bausteine für Projekte aus dem [Sentinel-Seed-Template](https://github.com/blackforestsentinel/seed-template). Projekte ziehen sie als Dependency mit fester Version, statt Code zu kopieren.

| Paket | Registry | Inhalt |
| --- | --- | --- |
| [`Bfs.Seed.Functions.Core`](dotnet/src/Bfs.Seed.Functions.Core) | nuget.org | `AddSeedCore()`: Application Insights mit sparsamen Log-Voreinstellungen, `[FrequentTimer]`, `SeedOptions`, `SeedHealthReport` mit bald ablaufenden Secrets, `SeedSecrets` mit Prüfung beim Start |
| [`@blackforestsentinel/seed-web-core`](web/packages/seed-web-core) | npm | `loadRuntimeConfig()`, `createHttpClient()` |
| [`Bfs.Seed.Auth`](dotnet/src/Bfs.Seed.Auth) | nuget.org | `UseSeedAuth()`: Token-Prüfung gegen Entra ID, `[RequireCapability]`, `[RequireAnyRole]`, `[AllowWithoutRole]`, `[AllowAnonymous]`; Analyzer im Build: Functions ohne Berechtigungsangabe, `[AllowAnonymous]` neben anderen Angaben, häufige Timer und Unterdrückungen ohne Begründung |
| [`@blackforestsentinel/seed-web-auth`](web/packages/seed-web-auth) | npm | `createSeedAuth()`: Login per MSAL, Access-Tokens für die API und für Microsoft Graph |
| [`@blackforestsentinel/seed-web-people`](web/packages/seed-web-people) | npm | React-Komponenten für Personen: `Avatar`, `CurrentUserMenu`, `PeoplePicker`, `PersonCard`, `SignInPage`, `AccessDenied`, Daten aus Microsoft Graph im Browser |
| [`Bfs.Seed.Mcp`](dotnet/src/Bfs.Seed.Mcp) | nuget.org | `AddSeedMcp()`: MCP-Server unter `/api/mcp` mit Metadaten nach RFC 9728, Werkzeuge per Attribut, Capabilities je Werkzeug |
| [`Bfs.Seed.Storage`](dotnet/src/Bfs.Seed.Storage) | nuget.org | `AddSeedStorage()`: Clients für Table, Blob und Queue (Managed Identity, lokal Azurite), Partition je `oid`/`tid`; typisierte Stores (`AddStore<T>()`) mit Transaktionen, Indizes, Abfragen mit Paging, Dateien, Jobs mit Outbox, Locks, Zählern, Migrationen und Backups; dazu das ältere Table-Repository mit ETag |
| [`Bfs.Seed.Storage.Testing`](dotnet/src/Bfs.Seed.Storage.Testing) | nuget.org | Storage im Speicher für Tests der Stores: Semantik und Grenzen von Azure Storage, steuerbare Uhr, Fehlerinjektion, Job-Host; ohne Azurite |
| [`Bfs.Seed.Storage.Ftps`](dotnet/src/Bfs.Seed.Storage.Ftps) | nuget.org | Backups der Stores auf einen Dateiserver per explizitem FTPS |
| [`Bfs.Seed.OpenApi`](dotnet/src/Bfs.Seed.OpenApi) | nuget.org | openapi.json (Swagger 2.0) beim Build aus Attributen an den HTTP-Functions, ohne Functions-Host; Grundlage für den Custom Connector der Power Platform, mit veralteten Operationen, Auswahllisten für Enums und einer Endpunkt-Tabelle für die README |
| [`Bfs.Seed.Extension`](dotnet/src/Bfs.Seed.Extension) | nuget.org | `AddSeedExtensionUpdates()`: Update-Endpunkt einer selbst gehosteten Browser-Erweiterung (`/api/extension/updates.xml`, signierte CRX aus dem Container `extension`), für die Verteilung per Intune |

`Bfs.Seed.OpenApi` wirkt beim Build: Das Paket bringt neben der Bibliothek ein Export-Werkzeug (`tools/`) und ein MSBuild-Target (`build/`) mit. Das Werkzeug ist kein eigenes Paket; sein Projekt `Bfs.Seed.OpenApi.Export` ist nicht packbar.

`Bfs.Seed.Auth` wirkt ebenfalls beim Build: Es bringt einen Roslyn-Analyzer mit (`analyzers/dotnet/cs/`), der in jedem Projekt mit `Bfs.Seed.Auth` oder `Bfs.Seed.Mcp` läuft. Die Regeln sind Fehler; abschalten lassen sie sich nur per `[SuppressMessage]` mit einer Begründung von mindestens 10 Zeichen, nicht per Pragma, `NoWarn` oder `.editorconfig`. Sein Projekt `Bfs.Seed.Analyzers` (netstandard2.0) ist nicht packbar; Regeln und Diagnose-IDs stehen in der [README von Bfs.Seed.Auth](dotnet/src/Bfs.Seed.Auth/README.md#regeln-im-build-analyzer). Neue Regeln kommen in `AnalyzerReleases.Unshipped.md`, beim Release nach `AnalyzerReleases.Shipped.md`.

## Entwickeln

```bash
cd dotnet && dotnet test --solution Bfs.Seed.slnx
cd web && npm install && npm run build && npm test
```

Die Integrationstests von `Bfs.Seed.Storage` laufen gegen Azurite (`npm install -g azurite`, dann `azurite --inMemoryPersistence --skipApiVersionCheck`). Ohne Azurite werden sie übersprungen, in der CI (`SEED_REQUIRE_AZURITE=true`) schlagen sie fehl. Die Tests der Stores laufen auf Fakes im Speicher; gegen Azurite und einen lokalen FTPS-Server nur auf Wunsch (`SENTINEL_STORAGE_AZURITE`, `SENTINEL_STORAGE_FTPS`, siehe [Tests von Bfs.Seed.Storage](dotnet/tests/Bfs.Seed.Storage.Tests/README.md)).

## Veröffentlichen

Alle Pakete erscheinen gemeinsam in der Version des Git-Tags. Im Repo stehen Versionen und Abhängigkeiten der npm-Pakete untereinander auf `0.0.0-dev`; [`web/scripts/set-version.mjs`](web/scripts/set-version.mjs) setzt sie im Workflow auf die Version des Tags. Veröffentlicht wird nur aus [`release.yml`](.github/workflows/release.yml), nie lokal:

```bash
git tag v0.1.0
git push origin v0.1.0
```

Der Tag muss auf einem Commit liegen, der schon auf `main` ist; sonst bricht der Workflow ab, bevor er baut. Die Actions in den Workflows sind auf den Commit gepinnt, Updates schlägt Dependabot vor ([`.github/dependabot.yml`](.github/dependabot.yml)).

Bauen, Testen und Packen laufen in eigenen Jobs ohne OIDC-Token und ohne Environment `release`; sie laden die Pakete (`.nupkg`/`.snupkg`, npm-Tarballs) als Artefakt hoch. Nur die Publish-Jobs `nuget` und `npm` bekommen das Token, laden die Artefakte herunter und veröffentlichen sie, ohne das Repo auszuchecken. Code aus Tests, Build-Tasks oder Abhängigkeiten kommt so nicht an das Token. [`web/.npmrc`](web/.npmrc) schaltet Lifecycle-Skripte der Abhängigkeiten ab (`ignore-scripts=true`), auch lokal; `npm run build` und `npm test` laufen weiter.

Der Workflow authentifiziert sich per Trusted Publishing (OIDC) bei nuget.org und npm. Einrichtung:

- **nuget.org:** Trusted-Publishing-Richtlinie für `blackforestsentinel/seed-packages`, Workflow `release.yml`, Environment `release`. Variable `NUGET_USER` im Environment `release` mit dem nuget.org-Benutzernamen.
- **npm:** Trusted Publisher je Paket auf npmjs.com (`seed-packages`, `release.yml`, Environment `release`, „Allow npm publish“). Eine neue Verbindung verfällt nach 48 Stunden, wenn bis dahin keine Veröffentlichung über sie läuft.
- **Neues npm-Paket:** Trusted Publishing lässt sich erst einrichten, wenn das Paket existiert. Der Workflow erkennt neue Pakete und stellt sie per `npm stage publish` bereit; dafür braucht das Environment `release` das Secret `NPM_STAGE_TOKEN` (Granular Token, „Read and write (stage only)“, Scope `@blackforestsentinel`). Online geht das Paket nach Freigabe mit 2FA: `npm stage list`, dann `npm stage approve <id>`, oder auf npmjs.com. Danach den Trusted Publisher einrichten und das Token löschen.
- **GitHub:** Environment `release` mit Schutzregel, damit nur Tags veröffentlichen.

## Sicherheit

Schwachstellen bitte vertraulich melden, nicht als Issue: siehe [SECURITY.md](SECURITY.md).

## Lizenz

MIT, siehe [LICENSE](LICENSE).
