namespace Orboard.Modules.HomeCloud.Models;

/// <summary>Gemeinsame Basis für alle HomeCloud-Dokumente in YesSql.</summary>
public abstract class HomeCloudEntity
{
    public long Id { get; set; }
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
}

public sealed class WidgetDefault : HomeCloudEntity
{
    public string Type { get; set; } = "";
}

public sealed class WidgetInstance : HomeCloudEntity
{
    public string Type { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; } = 6;
    public int H { get; set; } = 4;
    public string Config { get; set; } = "{}";
}

public sealed class Note : HomeCloudEntity
{
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Folder { get; set; } = NoteWidgetSettings.DefaultFolder;
    public bool Pinned { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string BaseVersion { get; set; } = "";
}

public sealed class CalendarEvent : HomeCloudEntity
{
    public string Name { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Etag { get; set; } = "";
    public string Title { get; set; } = "";
    public string Location { get; set; } = "";
    public string Description { get; set; } = "";
    public bool AllDay { get; set; }
    public string Recurrence { get; set; } = "never";
    public string RecurrenceRule { get; set; } = "";
    public DateTimeOffset? Until { get; set; }
    public string ExcludedDates { get; set; } = "";
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public string ICal { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class NoteFolder : HomeCloudEntity
{
    public string Name { get; set; } = "";
}

public sealed class LinkItem : HomeCloudEntity
{
    public long InstanceId { get; set; }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string LinkType { get; set; } = "external";
    public string? ContentItemId { get; set; }
    public string Icon { get; set; } = "";
    public bool CheckStatus { get; set; }
    public int Sort { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? ResolvedUrl { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? TargetTitle { get; set; }
}

public sealed class AppPassword : HomeCloudEntity
{
    public string Name { get; set; } = "";
    public string Hash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class AssistantAccess : HomeCloudEntity
{
    public string Name { get; set; } = "";
    public string Hash { get; set; } = "";
    public int Calendar { get; set; }
    public int Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class KnowledgeBaseSyncOutbox : HomeCloudEntity
{
    public string FolderContentItemId { get; set; } = "";
    public string OwnerUserId { get; set; } = "";
    public string Operation { get; set; } = "sync";
    public string KnowledgeBaseUrl { get; set; } = "";
    public string KnowledgeBaseTokenEnv { get; set; } = "";
    public string KnowledgeBaseName { get; set; } = "";
    public string Status { get; set; } = "pending";
    public string Error { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class WolDevice : HomeCloudEntity
{
    public long InstanceId { get; set; }
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Mac { get; set; } = "";
    public string Ip { get; set; } = "";
    public int Sort { get; set; }
    public bool Visible { get; set; }
}

public static class HomeCloudKinds
{
    public const string Widget = "widget";
    public const string WidgetDefault = "widget-default";
    public const string Note = "note";
    public const string NoteFolder = "note-folder";
    public const string Event = "event";
    public const string Link = "link";
    public const string AppPassword = "app-password";
    public const string Assistant = "assistant";
    public const string WolDevice = "wol-device";
    public const string KnowledgeBaseSyncOutbox = "knowledge-base-sync-outbox";
    public const string PostitKey = "postit";
}
