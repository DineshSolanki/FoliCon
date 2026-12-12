#nullable enable annotations

﻿using FoliCon.Modules.Connectors;

namespace FoliCon.Models.Data.Dialog;

public class SearchResultDialogParams : DialogParamContainer
{
    public string SearchMode { get; set; }
    internal string? SearchProviderId { get; init; }
    internal string? PublisherId { get; init; }
    internal bool IsHierarchySearch { get; init; }
    internal bool IsAssignmentPicker { get; init; }
    internal string? InitialSearchText { get; init; }
    public string Query { get; set; }
    public string FolderPath { get; set; }
    internal ConnectorRegistry Connectors { get; init; }
    internal ConnectorSearchResult SearchResult { get; init; }
    internal bool AllowAutomaticRetry { get; init; }
    internal Action<ListItem, string> PickPoster { get; init; }
}
