# Setup

## Voraussetzungen

- .NET 10 SDK
- SQLite für die Orchard-Core-Datenbank
- Keycloak für einen OpenID-Connect-Login
- Optional: Grafana für Dashboard-Widgets

## Konfiguration

Die Konfiguration erfolgt über die üblichen ASP.NET-Core- und Orchard-Core-Einstellungen. Zugangsdaten und Client-Secrets werden ausschließlich über einen sicheren Secret-Speicher oder Umgebungsvariablen bereitgestellt und werden nicht committet.

Wichtige Einstellungen:

- OIDC-Authority, Client-ID und Callback-URL
- Optionaler Schalter für unsichere Cookies nur bei lokalen HTTP-Tests
- Grafana-Dashboard-URL und optionale Borderless-Darstellung im Widget-Editor

## Build und Start

```bash
dotnet restore Orboard.slnx
dotnet build Orboard.slnx -c Release
dotnet run --project Orboard.csproj
```

Eine gültige Basis-URL und die benötigten OIDC-Einstellungen werden über die Konfiguration bereitgestellt.

## Daten und Migrationen

Orchard Core führt beim Start die notwendigen Datenmigrationen aus. Vor Updates werden Backups der Anwendungs- und Datenbankdaten empfohlen. Die Datenbankdatei wird nicht manuell bearbeitet.

## Reverse Proxy

Bei Betrieb hinter einem TLS-terminierenden Reverse Proxy werden Host sowie `X-Forwarded-For` und `X-Forwarded-Proto` weitergeleitet. Die Forwarded-Headers-Verarbeitung ist in `Program.cs` aktiviert.

## Grafana-Einbettung

Für iframe-Einbettungen werden `allow_embedding` und eine passende `frame-ancestors`-Richtlinie auf der Grafana-Seite benötigt. Zugangsdaten gehören nicht in Dashboard-URLs.
