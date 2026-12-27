using System.Security.Cryptography;
using System.Text;
using Orboard.Modules.HomeCloud.Models;
using YesSql.Indexes;

namespace Orboard.Modules.HomeCloud.Data;

/// <summary>
/// EinYesSql-Dokument für einen HomeCloud-Eintrag. Der fachliche Inhalt liegt
/// als JSON in Payload; UserId, Kind und Key sind für Abfragen indiziert.
/// </summary>
public sealed class HomeCloudRecord
{
    public long Id { get; set; }
    public long Version { get; set; }
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Key { get; set; } = "";
    public string Payload { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uid { get; set; } = "";
}

public sealed class HomeCloudRecordIndex : MapIndex
{
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Key { get; set; } = "";
}

public sealed class HomeCloudRecordIndexProvider : IndexProvider<HomeCloudRecord>
{
    public override void Describe(DescribeContext<HomeCloudRecord> context)
    {
        context.For<HomeCloudRecordIndex>().Map(record => new HomeCloudRecordIndex
        {
            UserId = record.UserId,
            Kind = record.Kind,
            Key = record.Key,
        });
    }
}

/// <summary>
/// Einzige Indexzeile pro Benutzer für das Postit. Die Unique-Constraint in der
/// Migration ist die datenbankseitige Garantie auch bei parallelen Requests.
/// </summary>
public sealed class HomeCloudPostitIndex : MapIndex
{
    public string UserId { get; set; } = "";
}

public sealed class HomeCloudPostitIndexProvider : IndexProvider<HomeCloudRecord>
{
    public override void Describe(DescribeContext<HomeCloudRecord> context)
    {
        context.For<HomeCloudPostitIndex>()
            .When(record => record.Kind == HomeCloudKinds.Note && record.Key == HomeCloudKinds.PostitKey)
            .Map(record => new HomeCloudPostitIndex { UserId = record.UserId });
    }
}

/// <summary>Datenbank-Backstop gegen doppelte Kalender-Dateinamen pro Benutzer.</summary>
public sealed class HomeCloudCalendarNameIndex : MapIndex
{
    public string Key { get; set; } = "";
}

public sealed class HomeCloudCalendarNameIndexProvider : IndexProvider<HomeCloudRecord>
{
    public override void Describe(DescribeContext<HomeCloudRecord> context)
    {
        context.For<HomeCloudCalendarNameIndex>()
            .When(record => record.Kind == HomeCloudKinds.Event && !string.IsNullOrEmpty(record.Name))
            .Map(record => new HomeCloudCalendarNameIndex { Key = HomeCloudCalendarKeys.Create("name", record.UserId, record.Name) });
    }
}

/// <summary>Datenbank-Backstop gegen doppelte Kalender-UIDs pro Benutzer.</summary>
public sealed class HomeCloudCalendarUidIndex : MapIndex
{
    public string Key { get; set; } = "";
}

public sealed class HomeCloudCalendarUidIndexProvider : IndexProvider<HomeCloudRecord>
{
    public override void Describe(DescribeContext<HomeCloudRecord> context)
    {
        context.For<HomeCloudCalendarUidIndex>()
            .When(record => record.Kind == HomeCloudKinds.Event && !string.IsNullOrEmpty(record.Uid))
            .Map(record => new HomeCloudCalendarUidIndex { Key = HomeCloudCalendarKeys.Create("uid", record.UserId, record.Uid) });
    }
}

internal static class HomeCloudCalendarKeys
{
    public static string Create(string area, string userId, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{area}\0{userId}\0{value}")));
}
