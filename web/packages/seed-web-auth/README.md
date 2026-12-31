# @blackforestsentinel/seed-web-auth

Anmeldung per MSAL für Frontends in Projekten aus [Sentinel Seed](https://github.com/blackforestsentinel/seed-template). Die Werte kommen aus der Laufzeitkonfiguration, die das Terraform-Modul `sso` über die Pipeline in `config.json` schreibt.

```ts
import { createHttpClient, loadRuntimeConfig } from '@blackforestsentinel/seed-web-core';
import { createSeedAuth, isSeedAuthConfig } from '@blackforestsentinel/seed-web-auth';

const config = await loadRuntimeConfig<{ apiBaseUrl: string; auth?: unknown }>();
if (isSeedAuthConfig(config.auth)) {
  const auth = await createSeedAuth(config.auth);
  if (!auth.account) await auth.login();
  const api = createHttpClient({ baseUrl: config.apiBaseUrl, getAccessToken: auth.getAccessToken });
}
```

- `createSeedAuth()` schließt eine laufende Anmeldung per Redirect ab; danach ist `account` gesetzt.
- `getAccessToken()` holt Tokens still und leitet nur um, wenn Entra ID eine Interaktion verlangt. Dann wirft es `SeedAuthRedirectError`.
- `getAccessToken(scopes)` holt ein Token für genau diese Berechtigungen, etwa für Microsoft Graph (unten).
- Redirect-Ziel ist der Origin der Seite mit abschließendem Schrägstrich (`https://app.example.org/`). Das Terraform-Modul `sso` trägt genau diese Form für die Static Web App und in `dev` für `http://localhost:5173/` ein.
- `tenantId` muss eine GUID sein, wie sie das Modul `sso` schreibt. Mit `common`, `organizations` oder einem Domänennamen werfen `createSeedAuth()` und `createSeedExtensionAuth()` einen Fehler, statt Konten anderer Tenants anzunehmen. Der lokale Modus (`"mode": "local"`) hat keine `tenantId` und ist nicht betroffen.
- Browser-Erweiterungen nutzen statt `createSeedAuth()` den Einstieg `/extension` mit demselben Interface (unten, „Browser-Erweiterungen“).

## Stille Sitzungserneuerung

Entra ID begrenzt das Refresh-Token einer SPA auf 24 Stunden. Danach erneuert `seed-web-auth` die Sitzung in dieser Reihenfolge und geht erst zum nächsten Schritt, wenn der vorige scheitert:

1. Access-Token aus dem Cache oder per Refresh-Token, ohne iframe.
2. `ssoSilent` mit dem Benutzernamen als `loginHint` in einem unsichtbaren iframe. Das nutzt die Sitzung bei Entra ID statt des abgelaufenen Refresh-Tokens, braucht aber die Bridge-Seite (unten) und Cookies von Drittanbietern.
3. Umleitung zu Entra ID mit `loginHint` und `prompt=none`: Mit Sitzung kommt die Seite sofort zurück, ohne Sitzung mit einem Fehler statt eines Anmeldedialogs. Erst der nächste Versuch im selben Tab ist interaktiv.

Netzwerkfehler leiten nicht um, alle anderen Fehler beim stillen Erneuern schon; auch `timed_out` und `redirect_bridge_timeout`, die MSAL statt eines `InteractionRequiredAuthError` meldet. Parallele Aufrufe teilen sich eine Erneuerung. Der Benutzername liegt im `localStorage`, damit auch ein neuer Tab still anmelden kann; `logout()` löscht ihn. Wer noch nie angemeldet war, wird direkt interaktiv umgeleitet.

### Neuer Tab und Neustart des Browsers

Die Tokens gelten je Tab. Wer in diesem Browser schon angemeldet war, wird deshalb in einem neuen Tab schon in `createSeedAuth()` still angemeldet: erst per `ssoSilent`, dann, wenn das iframe scheitert, per Umleitung mit `prompt=none`. Mit gültiger Sitzung bei Entra ID erscheint so keine Anmeldeseite. Ohne Sitzung kommt die Seite ohne Konto zurück, und die App zeigt ihre Anmeldeseite; der nächste `login()` ist interaktiv.

- Höchstens eine solche Umleitung je Tab, bis wieder eine Anmeldung gelingt.
- Keine Umleitung nach `logout()`, ohne Netz, in einem iframe (etwa einem Add-in) und bei gesperrtem `sessionStorage`.
- Verweigert Entra ID die Anmeldung, etwa ohne App-Rolle (`AADSTS50105`), wirft `createSeedAuth()` nach der Rückkehr diesen Fehler wie nach `login()`.
- `createSeedAuth(config, { silentRedirect: false })` schaltet sie ab, etwa für Seiten, die auch ohne Anmeldung nützlich sind.
- Apps, die bisher selbst beim Start `login()` aufgerufen haben, brauchen das nicht mehr. Bleibt es stehen, folgt auf den stillen Versuch sofort die interaktive Anmeldung.

Wie lange die Sitzung bei Entra ID gilt, bestimmt der Tenant, etwa per Conditional Access (Anmeldehäufigkeit, dauerhafte Browsersitzung). Die Umleitung verlängert sie nicht.

### Bridge-Seite

MSAL 5 lädt die Redirect-URI der stillen Anmeldung im iframe und erwartet dort eine eigene Seite, die die Antwort per `broadcastResponseToMainFrame` an die App weiterreicht. Die Startseite der App kann das nicht. Ohne Bridge-Seite überspringt `seed-web-auth` den Schritt `ssoSilent` und leitet direkt um.

```html
<!-- frontend/redirect.html, in vite.config.ts als zweiter Einstieg -->
<script type="module" src="/src/redirect.ts"></script>
```

```ts
// frontend/src/redirect.ts
import { handleSeedAuthRedirect } from '@blackforestsentinel/seed-web-auth/bridge';
void handleSeedAuthRedirect();
```

Die Redirect-URI `<origin>/redirect.html` trägt das Modul `sso` mit `spa_redirect_bridge_path = "/redirect.html"` ein und schreibt `redirectBridgePath` in `config.json`.

## Tokens für Microsoft Graph

`getAccessToken()` ohne Argument liefert das Token für die API. Mit einer Liste von Scopes liefert es eines für genau diese, etwa für Graph:

```ts
const token = await auth.getAccessToken(['https://graph.microsoft.com/User.ReadBasic.All']);
```

- Dieselbe Reihenfolge wie für die API: Cache und Refresh-Token, dann `ssoSilent`, dann Umleitung.
- Parallele Aufrufe je Scope-Satz teilen sich eine Anfrage; die Reihenfolge der Scopes spielt keine Rolle.
- Fehlt die Einwilligung, leitet es je Tab und Scope-Satz höchstens zweimal um: erst ohne Dialog, dann mit, damit die Person zustimmen kann. Danach wirft es `SeedAuthScopeError` statt erneut umzuleiten, und die App läuft ohne diese Berechtigungen weiter. Kommt die Umleitung mit `access_denied` zurück (Einwilligung abgelehnt oder nicht erlaubt), startet die App trotzdem.
- Ein Token für die API setzt den Merker für Graph nicht zurück, `logout()` schon.

`@blackforestsentinel/seed-web-people` holt so Fotos und Profile. Welche Graph-Berechtigungen das Frontend anfragt, steht in `config.json` unter `auth.directory` (Typ `SeedDirectoryConfig`); das Terraform-Modul `sso` schreibt den Teil, wenn `project.yaml` das Verzeichnis einschaltet:

```json
"auth": {
  "clientId": "…", "tenantId": "…", "apiScope": "…", "redirectBridgePath": "/redirect.html",
  "directory": {
    "scopes": ["https://graph.microsoft.com/User.Read", "https://graph.microsoft.com/User.ReadBasic.All", "https://graph.microsoft.com/People.Read", "https://graph.microsoft.com/Presence.Read.All"],
    "presence": true,
    "roleFilter": false,
    "servicePrincipals": false,
    "apiClientId": "<Client-ID der API-Registrierung>"
  }
}
```

Im lokalen Modus gibt es keinen Graph-Zugriff; `auth.directory.people` enthält dort erfundene Personen und Anwendungen (Typ `SeedLocalDirectoryConfig`).

## Browser-Erweiterungen

Eine Erweiterung (Edge, Chrome, Manifest V3) läuft unter `chrome-extension://<id>` statt auf einer Web-Origin. Umleitung der ganzen Seite, Token-Cache je Tab und Bridge-Seite passen dort nicht. Dafür gibt es den Einstieg `/extension`: `createSeedExtensionAuth()` liefert dasselbe Interface `SeedAuth` wie `createSeedAuth()`, damit laufen `createHttpClient`, `SeedUserProvider` und die Komponenten aus `@blackforestsentinel/seed-web-people` unverändert. Er meldet per Autorisierungscode mit PKCE über `chrome.identity.launchWebAuthFlow` an und lädt MSAL nicht (rund 3 KB gzip im Bundle).

```ts
import { createHttpClient, loadRuntimeConfig } from '@blackforestsentinel/seed-web-core';
import { createSeedExtensionAuth, isSeedAuthConfig, SeedAuthInteractionRequiredError } from '@blackforestsentinel/seed-web-auth/extension';

const config = await loadRuntimeConfig<{ apiBaseUrl: string; auth?: unknown }>({ url: chrome.runtime.getURL('config.json') });
if (isSeedAuthConfig(config.auth)) {
  const auth = await createSeedExtensionAuth(config.auth, { domainHint: 'example.org' });
  const api = createHttpClient({ baseUrl: config.apiBaseUrl, getAccessToken: auth.getAccessToken });
  try {
    render(await api.get('/api/items'));
  } catch (error) {
    if (error instanceof SeedAuthInteractionRequiredError) {
      // „Anmeldung erneuern“ anzeigen und erst nach dem Klick auth.login() aufrufen.
    }
  }
}
```

`getAccessToken(scopes?)` geht diese Stufen durch und nimmt die nächste nur, wenn die vorige scheitert:

1. Access-Token aus dem Speicher oder per Refresh-Token.
2. `launchWebAuthFlow` ohne Fenster (`interactive: false`) mit `prompt=none` und, solange das Konto bekannt ist, dem Benutzernamen als `login_hint`. Das nutzt die Sitzung bei Entra ID im Browser-Profil, etwa nach den 24 Stunden, die ein Refresh-Token einer SPA gilt, oder nach einem Browser-Neustart.
3. Kein Fenster: `SeedAuthInteractionRequiredError`. Für zusätzliche Berechtigungen (etwa Graph) gilt wie im Web `SeedAuthScopeError`, wenn nur die Einwilligung fehlt.

- Nur `login()` öffnet ein Fenster, mit `domain_hint` und, falls bekannt, `login_hint`. Die App ruft es nur nach einem Klick auf. Nirgends leitet der Einstieg die Seite um.
- `account` (Name, Benutzername, `oid`, `tid`) liegt im selben Bereich wie die Tokens und kommt beim Start sofort von dort, ohne Netz und ohne Token; ein neuer Tab kann also gleich den Namen zeigen. Dort liegt auch der Benutzername für `login_hint`, damit der Service Worker ihn kennt.
- Die Tokens gelten für alle Seiten und den Service Worker der Erweiterung gemeinsam. `tokenStorage: 'session'` (Default) legt Tokens und Konto in `chrome.storage.session`: nur im Speicher, nach einem Neustart meldet Stufe 2 still neu an. In `chrome.storage.local` liegt dann nur ein Merker ohne Angaben zur Person, dass jemand angemeldet ist; nach einem Neustart geht Stufe 2 deshalb ohne `login_hint`. Ist das Browser-Profil bei Entra ID mit mehreren Konten angemeldet, kann Entra ID dann nicht wählen, und die Person meldet sich einmal per `login()` an. `tokenStorage: 'local'` legt Tokens und Konto in `chrome.storage.local`, wo sie Neustarts überdauern, solange das Refresh-Token gilt (Warnung unten). Beim Start löscht `createSeedExtensionAuth()` Tokens und Konto aus dem jeweils anderen Bereich; nach einem Wechsel zurück auf `'session'` bleiben weder Refresh-Token noch Konto liegen, ebenso wenig ein Konto, das eine ältere Version in `chrome.storage.local` abgelegt hat.
- Meldet sich eine andere Seite der Erweiterung an oder ab, übernimmt jede Seite das Konto über `chrome.storage.onChanged`, aber nur zusammen mit den Tokens aus dessen ID-Token. Ein Konto, das jemand allein in den Speicher schreibt, ändert weder `account` noch den `login_hint`.
- Parallele Aufrufe teilen sich eine Erneuerung, auch über Tabs hinweg (`navigator.locks`).
- Scheitert Stufe 2, versucht der Einstieg sie für denselben Scope-Satz in dieser Browser-Sitzung nicht noch einmal, sondern wirft sofort; `login()` setzt das zurück. Netzwerk- und Serverfehler des Token-Endpunkts lösen Stufe 2 nicht aus, sondern gehen weiter.
- `logout()` löscht Tokens, Konto und Merker in beiden Bereichen; nach einem Neustart meldet Stufe 2 dann nicht mehr still an. Die Sitzung bei Entra ID gehört dem Browser-Profil und bleibt.
- `redirectBridgePath` aus der Konfiguration gilt hier nicht; sonst ist sie dieselbe wie im Web, auch `directory` für Graph.

> **Warnung zu `tokenStorage: 'local'`:** `chrome.storage.local` lesen und schreiben auch die Content Scripts der Erweiterung, die in fremden Webseiten laufen. Das Refresh-Token und das Konto (Name, Benutzername, `oid`, `tid`) liegen dann unverschlüsselt im Browser-Profil auf der Platte; eine Lücke in einem Content Script reicht, um sie abzugreifen. Mit dem Refresh-Token lassen sich bis zu 24 Stunden lang Tokens für die API holen, mit Einwilligung auch für Graph. Beim Default `'session'` bleiben, Stufe 2 überbrückt Neustarts ohne Fenster. Den Zugriff auf `chrome.storage.session` nie per `chrome.storage.session.setAccessLevel()` für Content Scripts öffnen (`TRUSTED_AND_UNTRUSTED_CONTEXTS`); dann gälte dort dasselbe.

Einrichtung:

- `manifest.json` braucht `"permissions": ["identity", "storage"]`. `host_permissions` für Entra ID oder die API sind nicht nötig. Mit `key` im Manifest behält eine entpackte Erweiterung ihre ID; die Store-Version bekommt ihre ID vom Store.
- Die Redirect-URI ist `chrome.identity.getRedirectURL()`, also `https://<erweiterungs-id>.chromiumapp.org/`. Sie gehört an die SPA-Registrierung, damit der Token-Endpunkt die Einlösung mit `Origin: chrome-extension://<id>` annimmt; im Template je Umgebung über `auth.extraRedirectUris` in `project.yaml`. Die API muss die Origin `chrome-extension://<id>` per CORS zulassen (`hosting.corsAllowedOrigins`). Beides beschreibt die README von seed-template, Abschnitt „Browser-Erweiterungen“.
- `config.json` liegt im Paket der Erweiterung; die Pipeline aus seed-pipelines schreibt sie je Umgebung (Parameter `extension`).

## Capabilities im UI

Die API liefert unter `GET /api/me` die angemeldete Person samt Capabilities, aufgelöst aus ihren App-Rollen (`SeedUserInfo` aus `Bfs.Seed.Auth`). Das Frontend kennt die Zuordnung nicht, es blendet nur ein oder aus. Durchgesetzt werden die Rechte in der API per `[RequireCapability]`.

```tsx
import { IfCapability, SeedUserProvider, loadSeedUser, useCapabilities } from '@blackforestsentinel/seed-web-auth/react';

<SeedUserProvider load={() => loadSeedUser(http)}>
  <IfCapability capability="invoices.write" fallback={<p>Nur lesen</p>}>
    <button>Rechnung anlegen</button>
  </IfCapability>
</SeedUserProvider>

const canWrite = useCapabilities().has('invoices.write');
```

- `SeedUserProvider` lädt die Person einmal beim Einhängen; solange sie lädt, ohne Anmeldung oder bei einem Fehler sind keine Capabilities gesetzt und geschützte Elemente bleiben aus.
- `useSeedUser()` liefert `{ status, user }` mit `status` `loading`, `ready` oder `error`.
- `user.roleDetails` nennt die Anzeigenamen der Rollen aus `project.yaml` (`{ value: 'Admin', displayName: 'Administrator' }`), wenn die API sie liefert; `roleDisplayNames(user)` gibt sie in der Reihenfolge von `roles` zurück, ohne Anzeigenamen den Wert.
- Ohne React: `loadSeedUser(http)` und `hasCapability(user, 'invoices.write')` aus dem Haupteinstieg.

Der Einstieg `/react` braucht React ab Version 18 und lädt MSAL nicht.

## Lokaler Modus

Steht in `config.json` `"auth": { "mode": "local" }`, startet das Frontend ohne MSAL (`isSeedLocalAuthConfig()`); die API läuft dann mit `Auth:Mode = Local` und liefert unter `/api/me` den Entwicklungsnutzer mit seinen Capabilities.
