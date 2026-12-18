#region Data Models

/// <summary>Per-library counters captured during a collection build operation.</summary>
/// <param name="ServerId">Parent Plex server identifier.</param>
/// <param name="ServerName">Parent Plex server display name.</param>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="SectionId">Plex section ID.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="Processed">Number of distinct series processed in this library.</param>
/// <param name="TotalCollections">Total number of collections evaluated in this library.</param>
/// <param name="Created">Number of collections assigned in this library.</param>
/// <param name="Uploaded">Number of collection images uploaded in this library.</param>
/// <param name="AlreadyUploaded">Number of collection images already cached and skipped in this library.</param>
/// <param name="DeletedEmptyCollections">Number of empty collections deleted in this library.</param>
/// <param name="Errors">Count of errors encountered in this library.</param>
/// <param name="ThemesUploaded">Number of local collection themes uploaded in this library.</param>
/// <param name="ThemesAlreadyUploaded">Number of local collection themes already cached and skipped in this library.</param>
/// <param name="ThemeUrlsAttempted">Number of external Plex theme URLs attempted in this library.</param>
/// <param name="ThemeUrlsAlreadyApplied">Number of external Plex theme URLs already cached and skipped in this library.</param>
public sealed record CollectionLibrarySummary(
    string ServerId,
    string ServerName,
    string TargetTitle,
    int SectionId,
    bool IsMovie,
    int Processed,
    int TotalCollections,
    int Created,
    int Uploaded,
    int AlreadyUploaded,
    int DeletedEmptyCollections,
    int Errors,
    int ThemesUploaded = 0,
    int ThemesAlreadyUploaded = 0,
    int ThemeUrlsAttempted = 0,
    int ThemeUrlsAlreadyApplied = 0
);

/// <summary>Result returned by <see cref="CollectionService.BuildCollectionsAsync"/>.</summary>
/// <param name="Processed">Number of series processed.</param>
/// <param name="TotalCollections">Total number of collections evaluated across target libraries.</param>
/// <param name="Created">Number of collections successfully assigned.</param>
/// <param name="Uploaded">Number of posters uploaded.</param>
/// <param name="AlreadyUploaded">Number of collection images already set and skipped from re-uploading.</param>
/// <param name="Skipped">Number of items skipped.</param>
/// <param name="Errors">Count of errors encountered.</param>
/// <param name="DeletedEmptyCollections">Number of empty collections removed.</param>
/// <param name="CreatedCollections">List of metadata objects for created collections.</param>
/// <param name="UploadedDetails">List of specific uploaded asset details.</param>
/// <param name="DeletedCollections">List of deleted empty collection details.</param>
/// <param name="ErrorsList">List of specific error messages.</param>
/// <param name="TotalElapsed">The total time elapsed during the task.</param>
/// <param name="DryRun">Whether the run was executed as a dry run without modifying Plex.</param>
/// <param name="PerLibrary">Per-library execution summaries.</param>
/// <param name="CollectionsCreated">Number of brand-new collections created in Plex during this run.</param>
/// <param name="MetadataUpdated">Number of collections whose unlocked metadata was written to Plex.</param>
/// <param name="LockedFieldsSkipped">Number of locked collection metadata fields skipped to preserve user edits.</param>
/// <param name="UploadedByType">Uploaded artwork counts keyed by artwork type label.</param>
/// <param name="AlreadyUploadedByType">Skipped cached artwork counts keyed by artwork type label.</param>
/// <param name="CollectionsWithLockedFields">Number of collections containing at least one locked metadata field skipped during updates.</param>
/// <param name="ThemesUploaded">Number of local collection theme songs uploaded.</param>
/// <param name="ThemesAlreadyUploaded">Number of local collection theme songs already cached and skipped from re-uploading.</param>
/// <param name="ThemeUrlsAttempted">Number of external Plex theme URLs attempted.</param>
/// <param name="ThemeUrlsAlreadyApplied">Number of external Plex theme URLs already cached and skipped from re-applying.</param>
public sealed record BuildCollectionsResult(
    int Processed,
    int TotalCollections,
    int Created,
    int Uploaded,
    int AlreadyUploaded,
    int Skipped,
    int Errors,
    int DeletedEmptyCollections,
    List<CollectionAssignmentDetail> CreatedCollections,
    List<CollectionUploadDetail> UploadedDetails,
    List<CollectionDeletionDetail> DeletedCollections,
    List<string> ErrorsList,
    TimeSpan TotalElapsed,
    bool DryRun = false,
    List<CollectionLibrarySummary>? PerLibrary = null,
    int CollectionsCreated = 0,
    int MetadataUpdated = 0,
    int LockedFieldsSkipped = 0,
    Dictionary<string, int>? UploadedByType = null,
    Dictionary<string, int>? AlreadyUploadedByType = null,
    int CollectionsWithLockedFields = 0,
    int ThemesUploaded = 0,
    int ThemesAlreadyUploaded = 0,
    int ThemeUrlsAttempted = 0,
    int ThemeUrlsAlreadyApplied = 0
)
{
    /// <summary>Per-library execution summaries.</summary>
    public List<CollectionLibrarySummary> PerLibrary { get; init; } = PerLibrary ?? [];

    /// <summary>Uploaded artwork counts keyed by artwork type label.</summary>
    public Dictionary<string, int> UploadedByType { get; init; } = UploadedByType ?? new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Skipped cached artwork counts keyed by artwork type label.</summary>
    public Dictionary<string, int> AlreadyUploadedByType { get; init; } = AlreadyUploadedByType ?? new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Details of an uploaded collection asset removal operation.</summary>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="Label">Asset label (poster, backdrop, logo, square art, theme).</param>
/// <param name="CollectionName">Name of the collection.</param>
/// <param name="RatingKey">Plex collection rating key.</param>
/// <param name="FilesDeleted">Number of uploaded files removed from disk for this asset type.</param>
public sealed record CollectionAssetDeletionDetail(string TargetTitle, bool IsMovie, string Label, string CollectionName, int RatingKey, int FilesDeleted);

/// <summary>Result returned by <see cref="CollectionService.ClearCollectionAssetsAsync"/>.</summary>
/// <param name="DryRun">Whether the run was executed as a dry run without deleting files or modifying Plex.</param>
/// <param name="Processed">Number of collections inspected.</param>
/// <param name="ImagesDeleted">Number of uploaded collection image files removed from disk.</param>
/// <param name="ThemesDeleted">Number of uploaded collection theme audio files removed from disk.</param>
/// <param name="CacheEntriesRemoved">Number of entries removed from <c>collections_shokorelay.cache</c>.</param>
/// <param name="Errors">Count of errors encountered.</param>
/// <param name="DeletedDetails">Detailed list of cleared asset operations.</param>
/// <param name="ErrorsList">List of error messages encountered.</param>
/// <param name="TotalElapsed">Total elapsed time for the operation.</param>
public sealed record ClearCollectionAssetsResult(
    bool DryRun,
    int Processed,
    int ImagesDeleted,
    int ThemesDeleted,
    int CacheEntriesRemoved,
    int Errors,
    List<CollectionAssetDeletionDetail> DeletedDetails,
    List<string> ErrorsList,
    TimeSpan TotalElapsed
);

#endregion
