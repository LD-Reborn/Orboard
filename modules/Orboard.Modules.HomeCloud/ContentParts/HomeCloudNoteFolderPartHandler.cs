using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Localization;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Handlers;
using OrchardCore.ContentPreview;
using OrchardCore.DisplayManagement.Notify;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.ContentParts;

/// <summary>Weist Ordner dem Besitzer zu und synchronisiert optionale KB-Inhalte.</summary>
public sealed class HomeCloudNoteFolderPartHandler(
    IHttpContextAccessor httpContextAccessor,
    KnowledgeBaseSyncService knowledgeBaseSync,
    KnowledgeBaseSecurityService security,
    KnowledgeBaseSyncOutboxService outbox,
    INotifier notifier,
    IHtmlLocalizer<HomeCloudNoteFolderPartHandler> localizer) : ContentPartHandler<HomeCloudNoteFolderPart>
{
    public override Task InitializingAsync(
        InitializingContentContext context, HomeCloudNoteFolderPart part)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.User.Identity?.IsAuthenticated == true)
        {
            var userId = HomeCloudUser.Current(httpContext.User).Id;
            part.OwnerUserId = userId;
            context.ContentItem.Owner = userId;
        }
        return Task.CompletedTask;
    }

    public override async Task PublishedAsync(PublishContentContext context, HomeCloudNoteFolderPart part)
    {
        if (IsPreview())
        {
            return;
        }

        HomeCloudNoteFolderPart? previousPart = null;
        if (context.PreviousItem is not null)
        {
            context.PreviousItem.TryGet<HomeCloudNoteFolderPart>(out previousPart);
        }

        // Bei Deaktivierung oder Connection-Wechsel zuerst die alte, zuletzt
        // veröffentlichte Verbindung bereinigen. Ein Fehler stoppt den Publish.
        if (previousPart?.KnowledgeBaseSync == true &&
            (!part.KnowledgeBaseSync || !SameConnection(previousPart, part)))
        {
            await SynchronizeAsync(context.PreviousItem!, previousPart, remove: true);
        }

        if (part.KnowledgeBaseSync)
        {
            await SynchronizeAsync(context.ContentItem, part);
        }
    }

    public override async Task UnpublishedAsync(PublishContentContext context, HomeCloudNoteFolderPart part)
    {
        var publishedItem = context.PreviousItem;
        if (publishedItem is not null && publishedItem.TryGet<HomeCloudNoteFolderPart>(out var publishedPart))
        {
            await SynchronizeAsync(publishedItem, publishedPart, remove: true);
        }
    }

    public override async Task RemovedAsync(RemoveContentContext context, HomeCloudNoteFolderPart part)
    {
        if (context.NoActiveVersionLeft)
        {
            await SynchronizeAsync(context.ContentItem, part, remove: true);
        }
    }

    private async Task SynchronizeAsync(ContentItem contentItem, HomeCloudNoteFolderPart part, bool remove = false)
    {
        if (IsPreview() || (!remove && !part.KnowledgeBaseSync))
        {
            return;
        }
        if (remove && !part.KnowledgeBaseSync && string.IsNullOrWhiteSpace(part.KnowledgeBaseUrl))
        {
            return;
        }

        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.User.Identity?.IsAuthenticated != true)
        {
            return;
        }
        var user = HomeCloudUser.Current(httpContext.User);
        var cancellationToken = httpContext.RequestAborted;
        KnowledgeBaseSyncOutbox? operation = null;
        try
        {
            security.Validate(part.KnowledgeBaseUrl, part.KnowledgeBaseTokenEnv, part.KnowledgeBaseName);
            operation = await outbox.EnqueueAsync(contentItem, part, remove, user, cancellationToken);
            if (remove)
            {
                await knowledgeBaseSync.RemoveAsync(contentItem, cancellationToken);
            }
            else
            {
                await knowledgeBaseSync.SynchronizeAsync(contentItem, cancellationToken);
            }
            await outbox.MarkSucceededAsync(operation, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (operation is not null)
            {
                await outbox.MarkFailedAsync(operation, exception, CancellationToken.None);
            }
            await notifier.ErrorAsync(localizer[
                "KB-Synchronisation für Ordner {0} fehlgeschlagen.",
                contentItem.ContentItemId]);
            throw;
        }
    }

    private bool IsPreview() =>
        httpContextAccessor.HttpContext?.Features.Get<ContentPreviewFeature>()?.Previewing == true;

    private static bool SameConnection(HomeCloudNoteFolderPart left, HomeCloudNoteFolderPart right) =>
        string.Equals(left.KnowledgeBaseUrl, right.KnowledgeBaseUrl, StringComparison.Ordinal) &&
        string.Equals(left.KnowledgeBaseTokenEnv, right.KnowledgeBaseTokenEnv, StringComparison.Ordinal) &&
        string.Equals(left.KnowledgeBaseName, right.KnowledgeBaseName, StringComparison.Ordinal);
}
