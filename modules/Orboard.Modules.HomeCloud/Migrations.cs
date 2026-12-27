using Orboard.Modules.HomeCloud.Data;
using OrchardCore.Data.Migration;

namespace Orboard.Modules.HomeCloud;

public sealed class Migrations : DataMigration
{
    public async Task<int> CreateAsync()
    {
        await SchemaBuilder.CreateMapIndexTableAsync(typeof(HomeCloudRecordIndex), table => table
            .Column<string>("UserId")
            .Column<string>("Kind")
            .Column<string>("Key"), collection: null);
        await CreatePostitIndexAsync();
        await CreateCalendarIndexesAsync();
        return 3;
    }

    public async Task<int> UpdateFrom1Async()
    {
        await CreatePostitIndexAsync();
        return 2;
    }

    public async Task<int> UpdateFrom2Async()
    {
        await CreateCalendarIndexesAsync();
        return 3;
    }

    private async Task CreatePostitIndexAsync()
    {
        await SchemaBuilder.CreateMapIndexTableAsync(typeof(HomeCloudPostitIndex), table => table
            .Column<string>("UserId", column => column.Unique().WithLength(64)), collection: null);
    }

    private async Task CreateCalendarIndexesAsync()
    {
        await SchemaBuilder.CreateMapIndexTableAsync(typeof(HomeCloudCalendarNameIndex), table => table
            .Column<string>("Key", column => column.Unique().WithLength(64)), collection: null);
        await SchemaBuilder.CreateMapIndexTableAsync(typeof(HomeCloudCalendarUidIndex), table => table
            .Column<string>("Key", column => column.Unique().WithLength(64)), collection: null);
    }
}
