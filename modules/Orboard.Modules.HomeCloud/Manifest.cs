using OrchardCore.Modules.Manifest;

[assembly: Module(
    Id = "Orboard.Modules.HomeCloud",
    Name = "Orboard HomeCloud",
    Author = "Orboard",
    Version = "0.1.0",
    Description = "Homecloud-Dashboard mit Notizen, Kalender, Wetter, Links, Dateien, Wake-on-LAN, CalDAV und MCP.",
    Category = "HomeCloud",
    Dependencies = [
        "OrchardCore.Users",
        "OrchardCore.Contents",
        "OrchardCore.ContentTypes",
        "OrchardCore.Widgets",
        "OrchardCore.Flows",
        "OrchardCore.Autoroute",
        "OrchardCore.Title"
    ]
)]
