using OrchardCore.ContentManagement;
using OrchardCore.Flows.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Rendert die Widgets einer HomeCloud-Page für alle öffentlichen Page-Routen.</summary>
public sealed class HomeCloudPageRenderer(
    HomeCloudStore store,
    WidgetRenderer renderer)
{
    public async Task<IReadOnlyList<HomeCloudWidgetViewModel>> BuildWidgetsAsync(
        FlowPart flowPart, HomeCloudUserContext user, CancellationToken cancellationToken)
    {
        var widgets = new List<HomeCloudWidgetViewModel>();
        // Spalten bilden eigene Grid-Bereiche und stehen vor freien Widgets.
        // OrderBy ist stabil: Innerhalb beider Gruppen bleibt die CMS-Reihenfolge.
        var orderedWidgets = flowPart.Widgets
            .OrderBy(widget => widget.ContentType == CmsContentMigrations.ColumnContentTypeName ? 0 : 1);
        foreach (var widget in orderedWidgets)
        {
            var size = widget.TryGet<FlowMetadata>(out var flowMetadata) ? flowMetadata.Size : 100;
            if (widget.ContentType == CmsContentMigrations.ColumnContentTypeName)
            {
                widget.TryGet<HomeCloudColumnPart>(out var columnPart);
                if (!widget.TryGet<FlowPart>(out var columnFlow))
                {
                    continue;
                }

                var children = await BuildWidgetsAsync(columnFlow, user, cancellationToken);
                var title = widget.TryGet<TitlePart>(out var columnTitle) && !string.IsNullOrWhiteSpace(columnTitle.Title)
                    ? columnTitle.Title
                    : widget.DisplayText;
                widgets.Add(new HomeCloudWidgetViewModel
                {
                    ContentItemId = widget.ContentItemId,
                    IsColumn = true,
                    Hidden = columnPart?.Hidden == true,
                    Children = children,
                    Widget = new WidgetViewModel
                    {
                        Title = title,
                        Instance = new WidgetInstance { Type = "column" },
                    },
                    WidthColumns = HomeCloudWidgetViewModel.ColumnsForSize(size),
                    Height = columnPart is { Height: > 0 } ? columnPart.Height : ColumnHeight(children),
                });
                continue;
            }

            if (!widget.TryGet<HomeCloudWidgetPart>(out var widgetPart))
            {
                continue;
            }

            var legacyType = CmsContentMigrations.LegacyTypeFor(widget.ContentType);
            var instance = await store.GetAsync<WidgetInstance>(
                widgetPart.LegacyWidgetId, user.Id, HomeCloudKinds.Widget, cancellationToken);
            instance ??= new WidgetInstance
            {
                Id = widgetPart.LegacyWidgetId,
                Type = legacyType,
                Config = widgetPart.Config,
                W = 12,
                H = widgetPart.Height,
            };
            instance.Type = legacyType;
            instance.Config = widgetPart.Config;

            var rendered = await renderer.RenderAsync(instance, user,
                edit: instance.Type is "notes" or "postit", cancellationToken, isCms: true);
            rendered.CmsContentItemId = widget.ContentItemId;
            if (widget.TryGet<TitlePart>(out var titlePart) && !string.IsNullOrWhiteSpace(titlePart.Title))
            {
                rendered.Title = titlePart.Title;
            }
            else
            {
                rendered.Title = widget.DisplayText;
            }

            widgets.Add(new HomeCloudWidgetViewModel
            {
                ContentItemId = widget.ContentItemId,
                Part = widgetPart,
                Widget = rendered,
                WidthColumns = HomeCloudWidgetViewModel.ColumnsForSize(size),
                Height = widgetPart.Height > 0 ? widgetPart.Height : 4,
            });
        }
        ConnectNoteTargets(widgets);
        return widgets;
    }

    private static void ConnectNoteTargets(IReadOnlyList<HomeCloudWidgetViewModel> widgets)
    {
        var allWidgets = Flatten(widgets).ToList();
        foreach (var notes in allWidgets.Where(widget => widget.Widget.Instance.Type == "notes"))
        {
            // Ein Fallback aus dem globalen Store darf nicht auf ein nicht
            // mehr vorhandenes Postit zeigen. Nur die tatsächliche Page ist
            // hier die verbindliche Widget-Auswahl.
            notes.Widget.PostitTarget = null;
            var postit = allWidgets.FirstOrDefault(candidate =>
                candidate.Widget.Instance.Type == "postit" &&
                candidate.Widget.HasCmsFolderBinding == notes.Widget.HasCmsFolderBinding &&
                SameNoteFolder(notes.Widget, candidate.Widget));
            if (postit is null)
            {
                continue;
            }

            var isCmsPostit = postit.Widget.HasCmsFolderBinding &&
                !string.IsNullOrWhiteSpace(postit.Widget.CmsContentItemId);
            notes.Widget.PostitTarget = new NoteWidgetTarget(
                postit.Widget.Instance.Id,
                isCmsPostit ? postit.Widget.CmsContentItemId : null);
        }
    }

    private static bool SameNoteFolder(WidgetViewModel notes, WidgetViewModel postit)
    {
        if (notes.HasCmsFolderBinding || postit.HasCmsFolderBinding)
        {
            return notes.HasCmsFolderBinding == postit.HasCmsFolderBinding &&
                string.Equals(notes.FolderContentItemId, postit.FolderContentItemId, StringComparison.Ordinal);
        }
        return NoteWidgetSettings.FolderEquals(notes.Folder, postit.Folder);
    }

    private static IEnumerable<HomeCloudWidgetViewModel> Flatten(
        IEnumerable<HomeCloudWidgetViewModel> widgets)
    {
        foreach (var widget in widgets)
        {
            if (widget.IsColumn)
            {
                foreach (var child in Flatten(widget.Children))
                {
                    yield return child;
                }
            }
            else
            {
                yield return widget;
            }
        }
    }

    private static int ColumnHeight(IReadOnlyList<HomeCloudWidgetViewModel> children)
    {
        if (children.Count == 0)
        {
            return 4;
        }

        // Innerhalb einer Grid-Zeile bestimmt das höchste Child die Höhe.
        // Umbrechende Zeilen werden wiederum addiert.
        var rowHeights = new List<int>();
        var usedColumns = 0;
        var currentRowHeight = 0;
        foreach (var child in children)
        {
            var width = Math.Clamp(child.WidthColumns, 1, 12);
            if (usedColumns > 0 && usedColumns + width > 12)
            {
                rowHeights.Add(currentRowHeight);
                usedColumns = 0;
                currentRowHeight = 0;
            }

            usedColumns += width;
            currentRowHeight = Math.Max(currentRowHeight, Math.Max(1, child.Height));
            if (usedColumns == 12)
            {
                rowHeights.Add(currentRowHeight);
                usedColumns = 0;
                currentRowHeight = 0;
            }
        }

        if (usedColumns > 0)
        {
            rowHeights.Add(currentRowHeight);
        }
        return Math.Max(4, rowHeights.Sum());
    }
}
