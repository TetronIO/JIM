// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.ExampleData;
using JIM.Models.ExampleData.DTOs;
using JIM.Models.Utility;
namespace JIM.Data.Repositories;

public interface IExampleDataRepository
{
    public Task<List<ExampleDataSet>> GetExampleDataSetsAsync(bool withChangeTracking = false);
    public Task<List<ExampleDataSetHeader>> GetExampleDataSetHeadersAsync();
    public Task<ExampleDataSet?> GetExampleDataSetAsync(string name, string culture, bool withChangeTracking = false);
    public Task<ExampleDataSet?> GetExampleDataSetAsync(int id);
    public Task CreateExampleDataSetAsync(ExampleDataSet exampleDataSet);
    public Task UpdateExampleDataSetAsync(ExampleDataSet exampleDataSet);
    public Task DeleteExampleDataSetAsync(int exampleDataSetId);

    public Task<List<ExampleDataTemplate>> GetTemplatesAsync();

    /// <summary>
    /// Returns every Example Data Template attribute carrying an Expression, flattened with its template and
    /// Metaverse Object Type, for the attribute reader index (#2265).
    /// </summary>
    public Task<List<AttributeReaderCandidate>> GetAttributeReaderCandidatesAsync();
    public Task<List<ExampleDataTemplateHeader>> GetTemplateHeadersAsync();

    /// <summary>
    /// The Id and name of every Data Generation Template, read as a projection so a new or renamed template's name can
    /// be checked for a clash (#3298) without loading the templates, or returning a tracked instance a rename has
    /// already edited.
    /// </summary>
    public Task<IEnumerable<NamedItem<int>>> GetTemplateIdsAndNamesAsync();
    /// <summary>
    /// Retrieves a Data Generation Template.
    /// </summary>
    /// <param name="name">The name of the template to retrieve</param>
    public Task<ExampleDataTemplate?> GetTemplateAsync(string name);
    /// <summary>
    /// Retrieves a Data Generation Template.
    /// </summary>
    /// <param name="id">The id of the template to retrieve</param>
    public Task<ExampleDataTemplate?> GetTemplateAsync(int id);
    public Task<ExampleDataTemplateHeader?> GetTemplateHeaderAsync(int id);

    /// <summary>
    /// Persists a new Data Generation Template graph. Identical to <see cref="CreateTemplateGraphAsync"/>: a submitted
    /// template always references already-persisted entities, so creation is graph-safe by definition.
    /// </summary>
    public Task CreateTemplateAsync(ExampleDataTemplate template);

    /// <summary>
    /// Persists a newly-built template graph whose navigation properties reference entities that already exist in the
    /// database (Metaverse Object Types, Metaverse Attributes, Example Data Sets and their values). Existing entities
    /// (those with a key already set) are tracked as Unchanged so EF inserts only the new template, object type,
    /// attribute and child rows and wires foreign keys to the existing entities rather than trying to re-insert them.
    /// </summary>
    public Task CreateTemplateGraphAsync(ExampleDataTemplate template);

    /// <summary>
    /// Updates a Data Generation Template from a detached graph: the persisted template is loaded tracked and the
    /// incoming template's scalar and audit fields are copied onto it.
    /// </summary>
    /// <param name="template">The detached template carrying the new state. Its <c>Id</c> identifies the template to update.</param>
    /// <param name="replaceObjectTypes">
    /// When true, the persisted Object Types (and the template attributes and child rows below them) are deleted and
    /// replaced by the incoming graph's; the persisted entities that graph references (Metaverse Object Types,
    /// Metaverse Attributes, Connected System Object Type Attributes and Example Data Sets) are neither re-inserted nor
    /// modified. When false, the persisted children are left untouched, which is the scalar-only (rename) case.
    /// </param>
    /// <exception cref="InvalidOperationException">No template exists with the incoming template's id, or the incoming graph references an entity that does not exist.</exception>
    public Task UpdateTemplateAsync(ExampleDataTemplate template, bool replaceObjectTypes);
    public Task DeleteTemplateAsync(int templateId);

    /// <summary>
    /// Bulk creates Metaverse Objects in the database using batched persistence.
    /// </summary>
    /// <param name="metaverseObjects">The list of MetaverseObjects to persist.</param>
    /// <param name="batchSize">Number of objects to persist per batch. Smaller batches reduce memory pressure.</param>
    /// <param name="cancellationToken">The cancellation token to use to determine if the operation should be cancelled.</param>
    /// <param name="progressCallback">
    /// Optional callback fired once per batch with a <see cref="PersistenceProgress"/> payload describing
    /// total / persisted object counts, batch index / count, and elapsed persistence time so callers
    /// can derive an ETA.
    /// </param>
    /// <returns>The number of objects persisted.</returns>
    public Task<int> CreateMetaverseObjectsAsync(
        List<MetaverseObject> metaverseObjects,
        int batchSize,
        CancellationToken cancellationToken,
        Func<PersistenceProgress, Task>? progressCallback = null);
}