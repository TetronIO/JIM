// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Linq.Expressions;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Enums;
using JIM.Models.Localisation;
using JIM.Models.Resources;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Serilog;
using System.Diagnostics;
namespace JIM.PostgresData.Repositories;

public partial class MetaverseRepository : IMetaverseRepository
{
    // Picked up by the JIM diagnostic listener via the "JIM." prefix; named distinctly
    // from the Application-layer "JIM.Database" source to keep tooling traces unambiguous.
    private static readonly ActivitySource ActivitySource = new("JIM.PostgresData.Metaverse");

    #region accessors
    private PostgresDataRepository Repository { get; }
    #endregion

    #region constructors
    internal MetaverseRepository(PostgresDataRepository dataRepository)
    {
        Repository = dataRepository;
    }
    #endregion

    #region Metaverse Object Types

    public async Task<List<MetaverseObjectType>> GetMetaverseObjectTypesAsync(bool includeChildObjects)
    {
        if (includeChildObjects)
            return await Repository.Database.MetaverseObjectTypes
                .Include(q => q.Attributes.OrderBy(a => a.Name))
                .Include(q => q.PredefinedSearches)
                .OrderBy(x => x.Name)
                .ToListAsync();

        return await Repository.Database.MetaverseObjectTypes
            .Include(q => q.PredefinedSearches)
            .OrderBy(x => x.Name)
            .ToListAsync();
    }

    public async Task<List<MetaverseObjectTypeHeader>> GetMetaverseObjectTypeHeadersAsync()
    {
        var metaverseObjectTypeHeaders = await Repository.Database.MetaverseObjectTypes.OrderBy(t => t.Name).Select(t => new MetaverseObjectTypeHeader
        {
            Id = t.Id,
            Name = t.Name,
            PluralName = t.PluralName,
            Created = t.Created,
            AttributesCount = t.Attributes.Count,
            BuiltIn = t.BuiltIn,
            Icon = t.Icon,
            HasPredefinedSearches = t.PredefinedSearches.Count > 0,
            DeletionRule = t.DeletionRule,
            DeletionTriggerMode = t.DeletionTriggerMode,
            DeletionGracePeriod = t.DeletionGracePeriod
        }).ToListAsync();

        return metaverseObjectTypeHeaders;
    }

    public async Task<MetaverseObjectType?> GetMetaverseObjectTypeAsync(int id, bool includeChildObjects)
    {
        if (includeChildObjects)
            return await Repository.Database.MetaverseObjectTypes.Include(q => q.Attributes).SingleOrDefaultAsync(x => x.Id == id);

        return await Repository.Database.MetaverseObjectTypes.SingleOrDefaultAsync(x => x.Id == id);
    }

    public async Task<MetaverseObjectType?> GetMetaverseObjectTypeAsync(string name, bool includeChildObjects, bool withChangeTracking = false)
    {
        // Include returns a new query rather than mutating the one it is called on, so its result has to be assigned.
        // Discarding it silently returned the object type with an empty Attributes collection to a caller that had
        // asked for its attributes: seeding then re-added every binding it could not see, and a retry of a partial
        // seed died on the join table's primary key (issue #1287).
        IQueryable<MetaverseObjectType> query = Repository.Database.MetaverseObjectTypes;
        if (includeChildObjects)
            query = query.Include(q => q.Attributes);
        if (withChangeTracking)
            query = query.AsTracking();

        // Exact case-insensitive equality (not EF.Functions.ILike, which treats %, _ and \ in the
        // value as wildcards: a type named "Group" would otherwise be reachable by the pattern
        // "Gr_up"). EF translates ToLower() to PostgreSQL's lower(), and Trim(' ') to btrim(.., ' '), so this compares
        // names as the unique index IX_MetaverseObjectTypes_LowerTrimName does and can match at most one (#3298).
        var key = name.Trim(' ').ToLower();
        return await query.SingleOrDefaultAsync(q => q.Name.Trim(' ').ToLower() == key);
    }

    public async Task<MetaverseObjectType?> GetMetaverseObjectTypeByPluralNameAsync(string pluralName, bool includeChildObjects)
    {
        IQueryable<MetaverseObjectType> query = Repository.Database.MetaverseObjectTypes;
        if (includeChildObjects)
            query = query.Include(q => q.Attributes);

        // Exact case-insensitive equality, ignoring surrounding spaces as IX_MetaverseObjectTypes_LowerTrimPluralName does;
        // see the comment on GetMetaverseObjectTypeAsync(string, ...) above.
        var key = pluralName.Trim(' ').ToLower();
        return await query.SingleOrDefaultAsync(q => q.PluralName.Trim(' ').ToLower() == key);
    }

    public async Task CreateMetaverseObjectTypeAsync(MetaverseObjectType metaverseObjectType)
    {
        // Attach existing MetaverseAttributes so EF recognises them as existing entities
        // and only creates join-table entries (not duplicate attribute rows). Mirrors the
        // attach-then-Added pattern used in CreateMetaverseAttributeAsync.
        foreach (var attribute in metaverseObjectType.Attributes.Where(a => Repository.Database.Entry(a).State == EntityState.Detached))
        {
            Repository.Database.MetaverseAttributes.Attach(attribute);
        }

        Repository.Database.Entry(metaverseObjectType).State = EntityState.Added;
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Updates a Metaverse Object Type's own columns: its identity (name, plural name, icon), its deletion-rule
    /// configuration and its audit fields. Attribute bindings are deliberately NOT written here; they are the business
    /// of <see cref="AddAttributeObjectTypeBindingAsync"/> and <see cref="RemoveAttributeObjectTypeBindingAsync"/>,
    /// and no caller of this method changes them.
    /// </summary>
    /// <remarks>
    /// Written as load-then-SetValues rather than <c>DbSet.Update()</c> because callers routinely pass an object type
    /// that was loaded on a *different* DbContext: the portal's detail page loads it (with its attributes) inside a
    /// <c>using</c> block and saves minutes later on a fresh context. <c>Update()</c> traverses the whole graph, and
    /// attribute bindings are a many-to-many skip navigation whose join rows are not entities the tracker can
    /// recognise as already existing, so it inserted a join row per bound attribute and PostgreSQL rejected the batch
    /// on the join table's primary key. Nothing saved, and the Deletion Rules panel was unusable on any object type
    /// with attributes bound, which is every real one. <c>SetValues</c> copies scalar properties only and never looks
    /// at navigations, and the entity it copies onto is loaded without its attributes, so there is no graph to
    /// traverse. Guarded by <c>MetaverseObjectTypeUpdateDatabaseTests</c>; the in-memory provider enforces no unique
    /// constraint on the join table, so only a real database reproduces the fault.
    /// </remarks>
    public async Task UpdateMetaverseObjectTypeAsync(MetaverseObjectType metaverseObjectType)
    {
        // AsTracking is not optional: JIM.Web configures the context NoTracking, so without it this read returns a
        // detached entity, SetValues writes to an entry SaveChanges never looks at, and the update silently does
        // nothing while reporting success.
        var tracked = await Repository.Database.MetaverseObjectTypes
            .AsTracking()
            .SingleOrDefaultAsync(t => t.Id == metaverseObjectType.Id)
            ?? throw new InvalidOperationException($"Metaverse Object Type {metaverseObjectType.Id} no longer exists.");

        // Asserts the AsTracking above rather than trusting it: dropping it would make this method write nothing while
        // reporting success, which is exactly how the defect above shipped in the first place.
        Repository.Database.RequireTracked(tracked, nameof(UpdateMetaverseObjectTypeAsync),
            "The read above must call AsTracking(); JIM.Web configures the DbContext NoTracking.");

        // A caller working on this same context gets its own tracked instance back, so this is a self-copy and the
        // edits it already made are what get saved.
        Repository.Database.Entry(tracked).CurrentValues.SetValues(metaverseObjectType);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteMetaverseObjectTypeAsync(int metaverseObjectTypeId)
    {
        var metaverseObjectType = await Repository.Database.MetaverseObjectTypes.SingleOrDefaultAsync(x => x.Id == metaverseObjectTypeId);
        if (metaverseObjectType == null)
            return;

        // Row removal only; the caller enforces the safeguards. The database cascade removes the type's attribute
        // bindings, Predefined Searches and Example Data Template entries, and sets Object Matching Rule references
        // to null (see the FK delete behaviours in the model snapshot).
        Repository.Database.MetaverseObjectTypes.Remove(metaverseObjectType);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task<List<ObjectTypeReference>> GetMetaverseObjectTypeReferencesAsync(int metaverseObjectTypeId)
    {
        var references = new List<ObjectTypeReference>();

        var synchronisationRuleNames = await Repository.Database.SyncRules
            .Where(sr => sr.MetaverseObjectTypeId == metaverseObjectTypeId)
            .OrderBy(sr => sr.Name)
            .Select(sr => sr.Name)
            .ToListAsync();
        references.AddRange(synchronisationRuleNames.Select(name => new ObjectTypeReference
        {
            Kind = ObjectTypeReferenceKind.SynchronisationRule,
            Description = name
        }));

        var predefinedSearchNames = await Repository.Database.PredefinedSearches
            .Where(ps => ps.MetaverseObjectType.Id == metaverseObjectTypeId)
            .OrderBy(ps => ps.Name)
            .Select(ps => ps.Name)
            .ToListAsync();
        references.AddRange(predefinedSearchNames.Select(name => new ObjectTypeReference
        {
            Kind = ObjectTypeReferenceKind.PredefinedSearch,
            Description = name
        }));

        var exampleDataTemplateNames = await Repository.Database.ExampleDataTemplates
            .Where(t => t.ObjectTypes.Any(ot => ot.MetaverseObjectType.Id == metaverseObjectTypeId))
            .OrderBy(t => t.Name)
            .Select(t => t.Name)
            .ToListAsync();
        references.AddRange(exampleDataTemplateNames.Select(name => new ObjectTypeReference
        {
            Kind = ObjectTypeReferenceKind.ExampleDataTemplate,
            Description = name
        }));

        var boundAttributeNames = await Repository.Database.MetaverseObjectTypes
            .Where(t => t.Id == metaverseObjectTypeId)
            .SelectMany(t => t.Attributes)
            .OrderBy(a => a.Name)
            .Select(a => a.Name)
            .ToListAsync();
        references.AddRange(boundAttributeNames.Select(name => new ObjectTypeReference
        {
            Kind = ObjectTypeReferenceKind.AttributeBinding,
            Description = name
        }));

        return references;
    }
    #endregion

    #region metaverse attributes
    public async Task<IList<MetaverseAttribute>?> GetMetaverseAttributesAsync(bool withChangeTracking = false)
    {
        IQueryable<MetaverseAttribute> query = Repository.Database.MetaverseAttributes;
        if (withChangeTracking)
            query = query.AsTracking();

        return await query.OrderBy(x => x.Name).ToListAsync();
    }

    public async Task<List<MetaverseAttribute>> GetMetaverseAttributesForSchemaSyncAsync()
    {
        // AsTracking is required: the built-in schema synchronisation pass mutates these entities (Standard
        // Mapping additions/removals) and persists them via SaveBuiltInSchemaChangesAsync; the DbContext
        // defaults to NoTracking.
        return await Repository.Database.MetaverseAttributes
            .AsTracking()
            .Include(a => a.StandardMappings)
            .OrderBy(a => a.Name)
            .ToListAsync();
    }

    public async Task<List<MetaverseObjectType>> GetBuiltInMetaverseObjectTypesForSchemaSyncAsync()
    {
        // AsTracking is required: the built-in schema synchronisation pass adds attribute bindings to these
        // entities and persists them via SaveBuiltInSchemaChangesAsync; the DbContext defaults to NoTracking.
        return await Repository.Database.MetaverseObjectTypes
            .AsTracking()
            .Include(t => t.Attributes)
            .Where(t => t.BuiltIn)
            .OrderBy(t => t.Name)
            .ToListAsync();
    }

    public async Task<IList<MetaverseAttributeHeader>?> GetMetaverseAttributeHeadersAsync()
    {
        return await Repository.Database.MetaverseAttributes.OrderBy(a => a.Name).Select(a => new MetaverseAttributeHeader
        {
            Id = a.Id,
            Created = a.Created,
            Name = a.Name,
            BuiltIn = a.BuiltIn,
            Type = a.Type,
            AttributePlurality = a.AttributePlurality,
            ContributionMode = a.ContributionMode,
            MetaverseObjectTypes = a.MetaverseObjectTypes.Select(t => new KeyValuePair<int, string>(t.Id, t.Name))
        }).ToListAsync();
    }

    public async Task<PagedResultSet<MetaverseAttributeHeader>> GetMetaverseAttributeHeadersAsync(
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // Limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var query = BuildMetaverseAttributeHeaderQuery(searchQuery, sortBy, sortDescending);

        var totalResults = await query.CountAsync();

        var results = await ProjectMetaverseAttributeHeaders(query
                .Skip((page - 1) * pageSize)
                .Take(pageSize))
            .ToListAsync();

        return new PagedResultSet<MetaverseAttributeHeader>
        {
            Results = results,
            TotalResults = totalResults,
            PageSize = pageSize,
            CurrentPage = page
        };
    }

    /// <summary>
    /// The largest window <see cref="GetMetaverseAttributeHeadersRangeAsync"/> will return, bounding the latency of
    /// a single read. It matches the Metaverse Object header range cap (and is above the paged reader's page-size
    /// cap of 100) for the same reason: a page size is a number a person picked from a fixed list, whereas a
    /// virtualiser asks for however many rows the viewport needs, and a cap it can actually reach truncates the
    /// window silently, rendering the shortfall as blank rows. 500 puts it out of reach of any realistic viewport;
    /// see the arithmetic on the Metaverse Object cap in this file.
    /// </summary>
    private const int MaxAttributeHeaderWindowSize = 500;

    /// <inheritdoc/>
    public async Task<RangeResultSet<MetaverseAttributeHeader>> GetMetaverseAttributeHeadersRangeAsync(
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        AttributeDataType? typeFilter = null,
        AttributePlurality? pluralityFilter = null,
        bool? builtInFilter = null,
        int? objectTypeId = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        if (count > MaxAttributeHeaderWindowSize)
            count = MaxAttributeHeaderWindowSize;

        var query = BuildMetaverseAttributeHeaderQuery(
            searchQuery, sortBy, sortDescending, typeFilter, pluralityFilter, builtInFilter, objectTypeId);

        // Counting is the expensive half of a window read (it scans every matching attribute rather than a window
        // of them), so it is skipped entirely when the caller already holds the total. Sorting cannot change how
        // many attributes match, so a caller only has to re-count when the filters change.
        int? totalResults = null;
        if (includeTotalCount)
            totalResults = await query.CountAsync();

        var results = await ProjectMetaverseAttributeHeaders(query
                .Skip(offset)
                .Take(count))
            .ToListAsync();

        return new RangeResultSet<MetaverseAttributeHeader>
        {
            Results = results,
            TotalResults = totalResults
        };
    }

    /// <summary>
    /// Shared query core for the paged and range attribute-header reads: applies the name search filter, the
    /// optional type/plurality/built-in/Object Type filters, and the sort, so the two reads cannot drift apart.
    /// Callers own input validation and window clamping.
    /// </summary>
    private IQueryable<MetaverseAttribute> BuildMetaverseAttributeHeaderQuery(
        string? searchQuery,
        string? sortBy,
        bool sortDescending,
        AttributeDataType? typeFilter = null,
        AttributePlurality? pluralityFilter = null,
        bool? builtInFilter = null,
        int? objectTypeId = null)
    {
        var query = Repository.Database.MetaverseAttributes
            .Include(a => a.MetaverseObjectTypes)
            .AsQueryable();

        // Apply search filter
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchPattern = LikePattern.Contains(searchQuery);
            query = query.Where(a => EF.Functions.ILike(a.Name, searchPattern));
        }

        if (typeFilter.HasValue)
        {
            var typeFilterValue = typeFilter.Value;
            query = query.Where(a => a.Type == typeFilterValue);
        }

        if (pluralityFilter.HasValue)
        {
            var pluralityFilterValue = pluralityFilter.Value;
            query = query.Where(a => a.AttributePlurality == pluralityFilterValue);
        }

        if (builtInFilter.HasValue)
        {
            var builtInFilterValue = builtInFilter.Value;
            query = query.Where(a => a.BuiltIn == builtInFilterValue);
        }

        if (objectTypeId.HasValue)
        {
            var objectTypeIdValue = objectTypeId.Value;
            query = query.Where(a => a.MetaverseObjectTypes.Any(t => t.Id == objectTypeIdValue));
        }

        // Apply sorting
        return sortBy?.ToLower() switch
        {
            "name" => sortDescending
                ? query.OrderByDescending(a => a.Name)
                : query.OrderBy(a => a.Name),
            "type" => sortDescending
                ? query.OrderByDescending(a => a.Type)
                : query.OrderBy(a => a.Type),
            "plurality" => sortDescending
                ? query.OrderByDescending(a => a.AttributePlurality)
                : query.OrderBy(a => a.AttributePlurality),
            "builtin" => sortDescending
                ? query.OrderByDescending(a => a.BuiltIn)
                : query.OrderBy(a => a.BuiltIn),
            "created" => sortDescending
                ? query.OrderByDescending(a => a.Created)
                : query.OrderBy(a => a.Created),
            _ => sortDescending
                ? query.OrderByDescending(a => a.Name)
                : query.OrderBy(a => a.Name)
        };
    }

    /// <summary>
    /// Shared header projection for the paged and range attribute-header reads.
    /// </summary>
    private static IQueryable<MetaverseAttributeHeader> ProjectMetaverseAttributeHeaders(IQueryable<MetaverseAttribute> query)
    {
        return query.Select(a => new MetaverseAttributeHeader
        {
            Id = a.Id,
            Created = a.Created,
            Name = a.Name,
            BuiltIn = a.BuiltIn,
            Type = a.Type,
            AttributePlurality = a.AttributePlurality,
            ContributionMode = a.ContributionMode,
            MetaverseObjectTypes = a.MetaverseObjectTypes.Select(t => new KeyValuePair<int, string>(t.Id, t.Name))
        });
    }

    public async Task<MetaverseAttribute?> GetMetaverseAttributeAsync(int id, bool withChangeTracking = false)
    {
        var query = Repository.Database.MetaverseAttributes.AsQueryable();
        if (withChangeTracking)
            query = query.AsTracking();

        return await query.SingleOrDefaultAsync(x => x.Id == id);
    }

    public async Task<MetaverseAttribute?> GetMetaverseAttributeWithObjectTypesAsync(int id, bool withChangeTracking = false)
    {
        var query = Repository.Database.MetaverseAttributes
            .Include(a => a.MetaverseObjectTypes)
            .Include(a => a.StandardMappings)
            .AsQueryable();

        if (withChangeTracking)
            query = query.AsTracking();

        return await query.SingleOrDefaultAsync(x => x.Id == id);
    }

    public async Task<MetaverseAttribute?> GetMetaverseAttributeAsync(string name, bool withChangeTracking = false)
    {
        var query = Repository.Database.MetaverseAttributes.AsQueryable();
        if (withChangeTracking)
            query = query.AsTracking();

        // Resolve case-insensitively and ignoring surrounding spaces: attribute names are unique that way (#3298, the
        // unique index IX_MetaverseAttributes_LowerTrimName), so such a lookup is unambiguous, and callers such as the
        // hasAttribute: search resolve a typed / URL name that need not match the stored casing. Seeding relies on it
        // too: a built-in attribute an administrator already created by the same name is found and reused, rather than
        // created again and refused by the index. LOWER() equality rather than ILIKE, because an attribute name may
        // contain '_' or '%', which ILIKE would treat as wildcards; Trim(' ') becomes btrim(.., ' ').
        var key = name.Trim(' ').ToLower();
        return await query.SingleOrDefaultAsync(x => x.Name.Trim(' ').ToLower() == key);
    }

    public async Task<List<MetaverseAttributeStandardMapping>> GetStandardMappingsForObjectTypeAsync(int metaverseObjectTypeId)
    {
        // Deliberately not loaded as part of the Synchronisation Rule's graph: that graph is tracked and is the
        // editor's write path, whereas these are read-only hints. Queried from the mapping side so only the
        // mapping rows materialise (no attributes, no join rows), and left untracked (the DbContext default) so
        // nothing here can be mistaken for an edit at save time.
        return await Repository.Database.MetaverseAttributeStandardMappings
            .Where(m => m.MetaverseAttribute!.MetaverseObjectTypes.Any(t => t.Id == metaverseObjectTypeId))
            .OrderBy(m => m.MetaverseAttributeId)
            .ThenBy(m => m.Standard)
            .ThenBy(m => m.CounterpartName)
            .ToListAsync();
    }

    public async Task CreateMetaverseAttributeAsync(MetaverseAttribute attribute)
    {
        // Attach existing MetaverseObjectTypes so EF recognises them as existing entities
        // and only creates join table entries (not duplicate object type rows). The collection
        // is optional; a caller may create an unbound attribute (null or empty).
        foreach (var objectType in attribute.MetaverseObjectTypes ?? Enumerable.Empty<MetaverseObjectType>())
        {
            if (Repository.Database.Entry(objectType).State == EntityState.Detached)
                Repository.Database.MetaverseObjectTypes.Attach(objectType);
        }

        // Use Entry().State instead of Add() to avoid graph traversal that would
        // override the Unchanged state of the attached object types back to Added.
        Repository.Database.Entry(attribute).State = EntityState.Added;
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Updates a Metaverse Attribute and the Standard Mappings it owns.
    /// </summary>
    /// <remarks>
    /// Do NOT convert this to the load-then-SetValues shape used by
    /// <see cref="UpdateMetaverseObjectTypeAsync"/>. The two look alike but differ in what they own: an object type
    /// owns no child rows through this path (its attribute bindings are written by
    /// <see cref="AddAttributeObjectTypeBindingAsync"/> and <see cref="RemoveAttributeObjectTypeBindingAsync"/>),
    /// whereas an attribute's Standard Mappings are its own child rows, reconciled in place by the caller and
    /// persisted by this graph traversal. <c>SetValues</c> copies scalars only, so it would silently stop saving
    /// mapping edits. The graph traversal is safe here because every caller loads the attribute tracked on the same
    /// context it saves on; a caller that passed a detached attribute with its Object Types included would hit the
    /// same join-table duplicate-key fault the object type path did.
    /// </remarks>
    public async Task UpdateMetaverseAttributeAsync(MetaverseAttribute attribute)
    {
        Repository.Database.Update(attribute);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task<int> GetAttributeValueObjectCountAsync(int attributeId)
    {
        return await Repository.Database.MetaverseObjectAttributeValues
            .Where(v => v.AttributeId == attributeId)
            .Select(v => v.MetaverseObject)
            .Distinct()
            .CountAsync();
    }

    public async Task<int> GetAttributeValueObjectCountByTypeAsync(int attributeId, int metaverseObjectTypeId)
    {
        return await Repository.Database.MetaverseObjectAttributeValues
            .Where(v => v.AttributeId == attributeId && v.MetaverseObject.Type.Id == metaverseObjectTypeId)
            .Select(v => v.MetaverseObject)
            .Distinct()
            .CountAsync();
    }

    // Projections: an entity query on a tracking context would hand back the instance a rename has already edited, and
    // the item would clash with its own new name (#3298).
    public async Task<IEnumerable<NamedItem<int>>> GetMetaverseAttributeIdsAndNamesAsync() =>
        await Repository.Database.MetaverseAttributes
            .AsNoTracking()
            .Select(a => new NamedItem<int>(a.Id, a.Name))
            .ToListAsync();

    public async Task<IEnumerable<NamedItem<int>>> GetMetaverseObjectTypeIdsAndNamesAsync() =>
        await Repository.Database.MetaverseObjectTypes
            .AsNoTracking()
            .Select(t => new NamedItem<int>(t.Id, t.Name))
            .ToListAsync();

    public async Task<IEnumerable<NamedItem<int>>> GetMetaverseObjectTypeIdsAndPluralNamesAsync() =>
        await Repository.Database.MetaverseObjectTypes
            .AsNoTracking()
            .Select(t => new NamedItem<int>(t.Id, t.PluralName))
            .ToListAsync();

    public async Task<List<string>> GetAttributeNamesWithoutValuesAsync(int objectTypeId, IReadOnlyCollection<int> attributeIds) =>
        await Repository.Database.MetaverseAttributes
            .AsNoTracking()
            .Where(a => attributeIds.Contains(a.Id) &&
                        !Repository.Database.MetaverseObjectAttributeValues.Any(v =>
                            v.AttributeId == a.Id && !v.NullValue && v.MetaverseObject.Type.Id == objectTypeId))
            .OrderBy(a => a.Name)
            .Select(a => a.Name)
            .ToListAsync();

    public async Task<List<AttributeObjectTypeValueCount>> GetAttributeValueObjectCountsByTypeAsync(int attributeId)
    {
        return await Repository.Database.MetaverseObjectAttributeValues
            .Where(v => v.AttributeId == attributeId)
            .GroupBy(v => new { v.MetaverseObject.Type.Id, v.MetaverseObject.Type.Name, v.MetaverseObject.Type.PluralName })
            .Select(g => new AttributeObjectTypeValueCount
            {
                MetaverseObjectTypeId = g.Key.Id,
                MetaverseObjectTypeName = g.Key.Name,
                MetaverseObjectTypePluralName = g.Key.PluralName,
                // Distinct Metaverse Objects: an object holding multiple values for the attribute counts once.
                ObjectCount = g.Select(v => v.MetaverseObject.Id).Distinct().Count()
            })
            .ToListAsync();
    }

    /// <summary>
    /// Identifies the export Synchronisation Rule mappings that would be left with no sources at all once every
    /// source reading the attribute is removed. Such mappings are invalid configuration and must be removed as a
    /// knock-on. Excludes mappings already removed wholesale for targeting the attribute. When
    /// <paramref name="objectTypeId"/> is supplied, only mappings whose owning Synchronisation Rule targets that
    /// Metaverse Object Type are considered (the type-scoped unassign path); null considers all (the whole-delete path).
    /// Object Matching Rules are not considered here: their sources can only carry a Connected System attribute or
    /// an expression, never a Metaverse attribute, so removing a Metaverse attribute never leaves a matching rule
    /// source-less.
    /// </summary>
    private async Task<HashSet<int>> GetSourcelessParentsAsync(int attributeId, int? objectTypeId = null)
    {
        // Export mappings (not import mappings targeting the attribute) that have at least one source reading it, where
        // every remaining source reads it (so removing those sources empties the mapping).
        var exportMappingQuery = Repository.Database.SyncRuleMappings
            .Where(m => m.TargetMetaverseAttributeId != attributeId && m.Sources.Any(s => s.MetaverseAttributeId == attributeId));
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            exportMappingQuery = exportMappingQuery.Where(m => m.SyncRule != null && m.SyncRule.MetaverseObjectTypeId == typeId);
        }
        var exportMappingCounts = await exportMappingQuery
            .Select(m => new { m.Id, Total = m.Sources.Count, Removing = m.Sources.Count(s => s.MetaverseAttributeId == attributeId) })
            .ToListAsync();
        return exportMappingCounts.Where(x => x.Total == x.Removing).Select(x => x.Id).ToHashSet();
    }

    public async Task<List<AttributeReference>> GetAttributeReferencesAsync(int attributeId)
    {
        return await BuildAttributeReferencesAsync(attributeId, null);
    }

    public async Task<List<AttributeReference>> GetAttributeReferencesForObjectTypeAsync(int attributeId, int metaverseObjectTypeId)
    {
        return await BuildAttributeReferencesAsync(attributeId, metaverseObjectTypeId);
    }

    /// <summary>
    /// Builds the reference list for an attribute. When <paramref name="objectTypeId"/> is null the result is the
    /// whole-attribute blast radius (every binding, all Synchronisation-Rule references, Predefined Searches, Example
    /// Data templates and the global Service Settings SSO mapping). When it is supplied the result is scoped to that
    /// Metaverse Object Type: only the one binding, references owned by Synchronisation Rules that target the type,
    /// and Predefined Searches / Example Data templates that belong to the type; the global SSO mapping is excluded
    /// because it references the attribute globally, not per type.
    /// </summary>
    private async Task<List<AttributeReference>> BuildAttributeReferencesAsync(int attributeId, int? objectTypeId)
    {
        var db = Repository.Database;
        var references = new List<AttributeReference>();
        var sourcelessExportMappingIds = await GetSourcelessParentsAsync(attributeId, objectTypeId);

        // 1. Object Type bindings. Scoped: only the target type's binding. Global: every bound type.
        var bindingQuery = db.MetaverseObjectTypes.Where(t => t.Attributes.Any(a => a.Id == attributeId));
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            bindingQuery = bindingQuery.Where(t => t.Id == typeId);
        }
        var bindings = await bindingQuery.Select(t => new { t.Id, t.Name }).ToListAsync();
        references.AddRange(bindings.Select(b => new AttributeReference
        {
            Kind = AttributeReferenceKind.Binding,
            Id = b.Id,
            MetaverseObjectTypeId = b.Id,
            MetaverseObjectTypeName = b.Name,
            DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceBinding), b.Name)
        }));

        // 2. Import Attribute Flows (mappings whose target is this attribute), scoped to the owning rule's type.
        var importMappingQuery = db.SyncRuleMappings.Where(m => m.TargetMetaverseAttributeId == attributeId);
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            importMappingQuery = importMappingQuery.Where(m => m.SyncRule != null && m.SyncRule.MetaverseObjectTypeId == typeId);
        }
        var importMappings = await importMappingQuery
            .Select(m => new { m.Id, m.SyncRuleId, SyncRuleName = m.SyncRule != null ? m.SyncRule.Name : null })
            .ToListAsync();
        references.AddRange(importMappings.Select(m => new AttributeReference
        {
            Kind = AttributeReferenceKind.ImportAttributeFlow,
            Id = m.Id,
            SyncRuleId = m.SyncRuleId,
            SyncRuleName = m.SyncRuleName,
            DescriptionDetail = m.SyncRuleName != null
                ? JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceImportFlowInRule), m.SyncRuleName)
                : JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceImportFlowMapping), m.Id.ToString())
        }));

        // 3. Export Attribute Flow sources reading this attribute whose parent mapping survives, scoped to the type.
        var exportMappingsQuery = db.SyncRuleMappings
            .Where(m => m.TargetMetaverseAttributeId != attributeId && m.Sources.Any(s => s.MetaverseAttributeId == attributeId));
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            exportMappingsQuery = exportMappingsQuery.Where(m => m.SyncRule != null && m.SyncRule.MetaverseObjectTypeId == typeId);
        }
        var exportSources = await exportMappingsQuery
            .SelectMany(m => m.Sources
                .Where(s => s.MetaverseAttributeId == attributeId)
                .Select(s => new { SourceId = s.Id, MappingId = m.Id, m.SyncRuleId, SyncRuleName = m.SyncRule != null ? m.SyncRule.Name : null }))
            .ToListAsync();
        references.AddRange(exportSources
            .Where(s => !sourcelessExportMappingIds.Contains(s.MappingId))
            .Select(s => new AttributeReference
            {
                Kind = AttributeReferenceKind.ExportAttributeFlowSource,
                Id = s.SourceId,
                SyncRuleId = s.SyncRuleId,
                SyncRuleName = s.SyncRuleName,
                DescriptionDetail = s.SyncRuleName != null
                    ? JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceExportSourceInRule), s.SyncRuleName)
                    : JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceExportSourceMapping), s.SourceId.ToString())
            }));

        // 4. Export mappings removed as a knock-on because they would be left source-less (already type-scoped above).
        var sourcelessExportMappings = await db.SyncRuleMappings
            .Where(m => sourcelessExportMappingIds.Contains(m.Id))
            .Select(m => new { m.Id, m.SyncRuleId, SyncRuleName = m.SyncRule != null ? m.SyncRule.Name : null })
            .ToListAsync();
        references.AddRange(sourcelessExportMappings.Select(m => new AttributeReference
        {
            Kind = AttributeReferenceKind.ExportAttributeFlowMapping,
            Id = m.Id,
            SyncRuleId = m.SyncRuleId,
            SyncRuleName = m.SyncRuleName,
            DescriptionDetail = m.SyncRuleName != null
                ? JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceExportMappingInRuleRemoved), m.SyncRuleName)
                : JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceExportMappingRemoved), m.Id.ToString())
        }));

        // 5. Scoping criteria evaluating this attribute. Scoped via the owning rule's criteria-group tree, at any depth
        //    (a criterion missed here would be left pointing at nothing, and never match); global lists all.
        List<int> scopingCriterionIds;
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            var typeRuleIds = await db.SyncRules
                .Where(sr => sr.MetaverseObjectTypeId == typeId)
                .Select(sr => sr.Id)
                .ToListAsync();
            scopingCriterionIds = (await SyncRuleScopingTreeLoader.GetCriterionOwnershipAsync(db, typeRuleIds, attributeId))
                .Select(c => c.CriterionId)
                .ToList();
        }
        else
        {
            scopingCriterionIds = await db.SyncRuleScopingCriteria
                .Where(c => c.MetaverseAttributeId == attributeId)
                .Select(c => c.Id)
                .ToListAsync();
        }
        references.AddRange(scopingCriterionIds.Select(id => new AttributeReference
        {
            Kind = AttributeReferenceKind.ScopingCriterion,
            Id = id,
            DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceScopingCriterion), id.ToString())
        }));

        // 6. Object Matching Rules whose target is this attribute. Scoped to Synchronisation-Rule-owned rules targeting
        //    the type (object-type-owned rules are attribute-global and only cascade on whole-attribute delete).
        var matchingRuleTargetQuery = db.ObjectMatchingRules.Where(r => r.TargetMetaverseAttributeId == attributeId);
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            matchingRuleTargetQuery = matchingRuleTargetQuery.Where(r => r.SyncRule != null && r.SyncRule.MetaverseObjectTypeId == typeId);
        }
        var matchingRuleTargets = await matchingRuleTargetQuery
            .Select(r => new { r.Id, r.SyncRuleId, SyncRuleName = r.SyncRule != null ? r.SyncRule.Name : null })
            .ToListAsync();
        references.AddRange(matchingRuleTargets.Select(r => new AttributeReference
        {
            Kind = AttributeReferenceKind.ObjectMatchingRuleTarget,
            Id = r.Id,
            SyncRuleId = r.SyncRuleId,
            SyncRuleName = r.SyncRuleName,
            DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceObjectMatchingRule), r.Id.ToString())
        }));

        // 8. Predefined Search display columns showing this attribute, scoped to searches belonging to the type.
        var predefinedSearchAttributeQuery = db.PredefinedSearchAttributes.Where(x => x.MetaverseAttribute.Id == attributeId);
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            predefinedSearchAttributeQuery = predefinedSearchAttributeQuery.Where(x => x.PredefinedSearch.MetaverseObjectType.Id == typeId);
        }
        var predefinedSearchAttributes = await predefinedSearchAttributeQuery
            .Select(x => new { x.Id, SearchName = x.PredefinedSearch.Name })
            .ToListAsync();
        references.AddRange(predefinedSearchAttributes.Select(x => new AttributeReference
        {
            Kind = AttributeReferenceKind.PredefinedSearchAttribute,
            Id = x.Id,
            DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferencePredefinedSearchColumn), x.SearchName)
        }));

        // 9. Predefined Search criteria filtering on this attribute, scoped to searches belonging to the type via the
        //     search's criteria-group tree, at any depth (a criterion missed here is left filtering on an attribute the
        //     type no longer has); global lists all.
        List<int> predefinedSearchCriterionIds;
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            var typeSearchIds = await db.PredefinedSearches
                .Where(s => s.MetaverseObjectType.Id == typeId)
                .Select(s => s.Id)
                .ToListAsync();
            predefinedSearchCriterionIds = await PredefinedSearchCriteriaTreeLoader.GetCriterionIdsAsync(db, typeSearchIds, attributeId);
        }
        else
        {
            predefinedSearchCriterionIds = await db.PredefinedSearchCriteria
                .Where(x => x.MetaverseAttributeId == attributeId)
                .Select(x => x.Id)
                .ToListAsync();
        }
        references.AddRange(predefinedSearchCriterionIds.Select(id => new AttributeReference
        {
            Kind = AttributeReferenceKind.PredefinedSearchCriterion,
            Id = id,
            DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferencePredefinedSearchCriterion), id.ToString())
        }));

        // 10. Example Data template attributes generating values for this attribute, scoped to templates for the type.
        List<int> exampleDataTemplateAttributeIds;
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            exampleDataTemplateAttributeIds = await db.ExampleDataObjectTypes
                .Where(o => o.MetaverseObjectType.Id == typeId)
                .SelectMany(o => o.TemplateAttributes.Where(a => a.MetaverseAttribute != null && a.MetaverseAttribute.Id == attributeId))
                .Select(a => a.Id)
                .ToListAsync();
        }
        else
        {
            exampleDataTemplateAttributeIds = await db.ExampleDataTemplateAttributes
                .Where(x => x.MetaverseAttribute != null && x.MetaverseAttribute.Id == attributeId)
                .Select(x => x.Id)
                .ToListAsync();
        }
        references.AddRange(exampleDataTemplateAttributeIds.Select(id => new AttributeReference
        {
            Kind = AttributeReferenceKind.ExampleDataTemplateAttribute,
            Id = id,
            DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceExampleDataAttribute), id.ToString())
        }));

        // 11. Example Data template attribute dependencies. These reference the attribute globally (no per-type owning
        //     path), so they cascade only on whole-attribute delete, never on a type-scoped unassign.
        if (!objectTypeId.HasValue)
        {
            var exampleDataTemplateAttributeDependencies = await db.ExampleDataTemplateAttributeDependencies
                .Where(x => x.MetaverseAttribute.Id == attributeId)
                .Select(x => x.Id)
                .ToListAsync();
            references.AddRange(exampleDataTemplateAttributeDependencies.Select(id => new AttributeReference
            {
                Kind = AttributeReferenceKind.ExampleDataTemplateAttributeDependency,
                Id = id,
                DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceExampleDataDependency), id.ToString())
            }));

            // 12. Service Settings SSO unique-identifier mapping. Global only: an unassign from one type must not clear
            //     a mapping that identifies users across the whole Metaverse.
            var ssoSettings = await db.ServiceSettings
                .Where(x => x.SSOUniqueIdentifierMetaverseAttribute != null && x.SSOUniqueIdentifierMetaverseAttribute.Id == attributeId)
                .Select(x => x.Id)
                .ToListAsync();
            references.AddRange(ssoSettings.Select(id => new AttributeReference
            {
                Kind = AttributeReferenceKind.ServiceSettingsSsoIdentifier,
                Id = id,
                DescriptionDetail = JimMessage.Create(MessageCatalogues.MetaverseReferences, nameof(MetaverseReferenceMessages.ReferenceSsoMapping))
            }));
        }

        return references;
    }

    public async Task CascadeDeleteMetaverseAttributeAsync(int attributeId)
    {
        var db = Repository.Database;
        var sourcelessExportMappingIds = await GetSourcelessParentsAsync(attributeId);

        // Leaf sources first: export mapping sources that read the attribute. Object Matching Rule sources can
        // never reference a Metaverse attribute directly (they only carry a Connected System attribute or an
        // expression), so there is no equivalent leaf-source removal for them here.
        var exportMappingSources = await db.SyncRuleMappingSources.Where(s => s.MetaverseAttributeId == attributeId).ToListAsync();
        db.SyncRuleMappingSources.RemoveRange(exportMappingSources);

        // Scoping criteria that evaluate the attribute.
        var scopingCriteria = await db.SyncRuleScopingCriteria.Where(c => c.MetaverseAttributeId == attributeId).ToListAsync();
        db.SyncRuleScopingCriteria.RemoveRange(scopingCriteria);

        // Import Attribute Flow mappings targeting the attribute. Their child sources have a nullable, set-null FK to
        // the mapping, so removing them explicitly first avoids leaving orphaned source rows behind.
        var importMappings = await db.SyncRuleMappings
            .Include(m => m.Sources)
            .Where(m => m.TargetMetaverseAttributeId == attributeId)
            .ToListAsync();
        foreach (var mapping in importMappings)
            db.SyncRuleMappingSources.RemoveRange(mapping.Sources);
        db.SyncRuleMappings.RemoveRange(importMappings);

        // Export mappings left source-less by removing their attribute-reading source: remove the mapping and any of
        // its remaining (now-orphaned) sources so no invalid, source-less mapping survives.
        var sourcelessExportMappings = await db.SyncRuleMappings
            .Include(m => m.Sources)
            .Where(m => sourcelessExportMappingIds.Contains(m.Id))
            .ToListAsync();
        foreach (var mapping in sourcelessExportMappings)
            db.SyncRuleMappingSources.RemoveRange(mapping.Sources);
        db.SyncRuleMappings.RemoveRange(sourcelessExportMappings);

        // Object Matching Rules targeting the attribute. Their sources cascade at the database (required FK), but we
        // remove them in-context for a clean, fully-tracked delete.
        var matchingRules = await db.ObjectMatchingRules
            .Include(r => r.Sources)
            .Where(r => r.TargetMetaverseAttributeId == attributeId)
            .ToListAsync();
        foreach (var rule in matchingRules)
            db.ObjectMatchingRuleSources.RemoveRange(rule.Sources);
        db.ObjectMatchingRules.RemoveRange(matchingRules);

        // Predefined Search display columns and criteria, and Example Data template attributes and dependencies. These
        // would be removed by database cascade anyway, but we remove them explicitly so nothing changes unaudited.
        // Tracked, because a column's foreign key to the attribute is a shadow property: without it EF Core does not know
        // to delete the column before the attribute, and the database's cascade removes the row first (#3401).
        var predefinedSearchAttributes = await db.PredefinedSearchAttributes.AsTracking().Where(x => x.MetaverseAttribute.Id == attributeId).ToListAsync();
        db.PredefinedSearchAttributes.RemoveRange(predefinedSearchAttributes);

        await ClearPredefinedSearchDefaultSortsAsync(attributeId, objectTypeId: null);

        var predefinedSearchCriteria = await db.PredefinedSearchCriteria.Where(x => x.MetaverseAttributeId == attributeId).ToListAsync();
        db.PredefinedSearchCriteria.RemoveRange(predefinedSearchCriteria);

        var exampleDataTemplateAttributes = await db.ExampleDataTemplateAttributes.Where(x => x.MetaverseAttribute != null && x.MetaverseAttribute.Id == attributeId).ToListAsync();
        db.ExampleDataTemplateAttributes.RemoveRange(exampleDataTemplateAttributes);

        var exampleDataTemplateAttributeDependencies = await db.ExampleDataTemplateAttributeDependencies.Where(x => x.MetaverseAttribute.Id == attributeId).ToListAsync();
        db.ExampleDataTemplateAttributeDependencies.RemoveRange(exampleDataTemplateAttributeDependencies);

        // Service Settings SSO unique-identifier: clear the mapping (set null) rather than delete the singleton row.
        var ssoSettings = await db.ServiceSettings
            .Where(x => x.SSOUniqueIdentifierMetaverseAttribute != null && x.SSOUniqueIdentifierMetaverseAttribute.Id == attributeId)
            .ToListAsync();
        foreach (var settings in ssoSettings)
            db.Entry(settings).Property("SSOUniqueIdentifierMetaverseAttributeId").CurrentValue = null;

        // Finally the attribute itself. The Object Type bindings (many-to-many) are removed by database cascade.
        var attribute = await db.MetaverseAttributes.FindAsync(attributeId);
        if (attribute != null)
            db.MetaverseAttributes.Remove(attribute);

        // Single SaveChanges wraps every removal above in one database transaction, leaving nothing dangling.
        await db.SaveChangesAsync();
    }

    public async Task CascadeUnassignAttributeFromObjectTypeAsync(int attributeId, int metaverseObjectTypeId)
    {
        var db = Repository.Database;

        // Single source of truth: remove exactly the type-scoped reference set the preview and audit are built from.
        var references = await BuildAttributeReferencesAsync(attributeId, metaverseObjectTypeId);
        var idsByKind = references.GroupBy(r => r.Kind).ToDictionary(g => g.Key, g => g.Select(r => r.Id).ToList());
        List<int> IdsOf(AttributeReferenceKind kind) => idsByKind.TryGetValue(kind, out var ids) ? ids : [];

        // Leaf sources first. Object Matching Rule sources can never reference a Metaverse attribute directly
        // (they only carry a Connected System attribute or an expression), so there is no equivalent leaf-source
        // removal for them here.
        var exportSourceIds = IdsOf(AttributeReferenceKind.ExportAttributeFlowSource);
        if (exportSourceIds.Count > 0)
            db.SyncRuleMappingSources.RemoveRange(await db.SyncRuleMappingSources.Where(s => exportSourceIds.Contains(s.Id)).ToListAsync());

        var scopingCriterionIds = IdsOf(AttributeReferenceKind.ScopingCriterion);
        if (scopingCriterionIds.Count > 0)
            db.SyncRuleScopingCriteria.RemoveRange(await db.SyncRuleScopingCriteria.Where(c => scopingCriterionIds.Contains(c.Id)).ToListAsync());

        // Whole mappings (import targets and source-less exports): remove with their sources.
        var mappingIds = IdsOf(AttributeReferenceKind.ImportAttributeFlow).Concat(IdsOf(AttributeReferenceKind.ExportAttributeFlowMapping)).ToList();
        if (mappingIds.Count > 0)
        {
            var mappings = await db.SyncRuleMappings.Include(m => m.Sources).Where(m => mappingIds.Contains(m.Id)).ToListAsync();
            foreach (var mapping in mappings)
                db.SyncRuleMappingSources.RemoveRange(mapping.Sources);
            db.SyncRuleMappings.RemoveRange(mappings);
        }

        // Whole Object Matching Rules targeting the attribute: remove with their sources.
        var ruleIds = IdsOf(AttributeReferenceKind.ObjectMatchingRuleTarget);
        if (ruleIds.Count > 0)
        {
            var rules = await db.ObjectMatchingRules.Include(r => r.Sources).Where(r => ruleIds.Contains(r.Id)).ToListAsync();
            foreach (var rule in rules)
                db.ObjectMatchingRuleSources.RemoveRange(rule.Sources);
            db.ObjectMatchingRules.RemoveRange(rules);
        }

        // Predefined Search display columns and criteria belonging to the type.
        var psAttrIds = IdsOf(AttributeReferenceKind.PredefinedSearchAttribute);
        if (psAttrIds.Count > 0)
            db.PredefinedSearchAttributes.RemoveRange(await db.PredefinedSearchAttributes.Where(x => psAttrIds.Contains(x.Id)).ToListAsync());

        await ClearPredefinedSearchDefaultSortsAsync(attributeId, metaverseObjectTypeId);

        var psCriterionIds = IdsOf(AttributeReferenceKind.PredefinedSearchCriterion);
        if (psCriterionIds.Count > 0)
            db.PredefinedSearchCriteria.RemoveRange(await db.PredefinedSearchCriteria.Where(x => psCriterionIds.Contains(x.Id)).ToListAsync());

        // Example Data template attributes belonging to the type.
        var edtAttrIds = IdsOf(AttributeReferenceKind.ExampleDataTemplateAttribute);
        if (edtAttrIds.Count > 0)
            db.ExampleDataTemplateAttributes.RemoveRange(await db.ExampleDataTemplateAttributes.Where(x => edtAttrIds.Contains(x.Id)).ToListAsync());

        // Finally the binding itself: remove the object type from the attribute's associations. The attribute row and
        // its bindings to other types are untouched. AsTracking is required (the Blazor DbContext defaults to
        // NoTracking) or the skip-navigation removal is invisible to SaveChanges and the join row silently survives.
        var attribute = await db.MetaverseAttributes
            .AsTracking()
            .Include(a => a.MetaverseObjectTypes)
            .SingleOrDefaultAsync(a => a.Id == attributeId);
        var bound = attribute?.MetaverseObjectTypes.SingleOrDefault(t => t.Id == metaverseObjectTypeId);
        if (bound != null)
            attribute!.MetaverseObjectTypes.Remove(bound);

        // Single SaveChanges wraps every removal above in one database transaction, leaving nothing dangling.
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Clears the default sort of every Predefined Search (of one Metaverse Object Type, or of any) that sorts by an
    /// attribute about to stop being one of its columns. The caller saves.
    /// </summary>
    private async Task ClearPredefinedSearchDefaultSortsAsync(int attributeId, int? objectTypeId)
    {
        var searches = await Repository.Database.PredefinedSearches
            .AsTracking()
            .Where(s => s.DefaultSortAttributeId == attributeId && (objectTypeId == null || s.MetaverseObjectType.Id == objectTypeId))
            .ToListAsync();
        foreach (var search in searches)
        {
            search.DefaultSortAttributeId = null;
            search.DefaultSortDescending = false;
        }
    }

    public async Task AddAttributeObjectTypeBindingAsync(int attributeId, int metaverseObjectTypeId)
    {
        // AsTracking is required: the Blazor DbContext defaults to NoTracking, so a mutation to the loaded
        // attribute's MetaverseObjectTypes skip-navigation would otherwise be invisible to SaveChanges and the
        // join row would silently never be written.
        var attribute = await Repository.Database.MetaverseAttributes
            .AsTracking()
            .Include(a => a.MetaverseObjectTypes)
            .SingleOrDefaultAsync(a => a.Id == attributeId)
            ?? throw new ArgumentException($"Metaverse Attribute {attributeId} not found.", nameof(attributeId));

        // Idempotent: nothing to do if already bound.
        if (attribute.MetaverseObjectTypes.Any(t => t.Id == metaverseObjectTypeId))
            return;

        var objectType = await Repository.Database.MetaverseObjectTypes
            .SingleOrDefaultAsync(t => t.Id == metaverseObjectTypeId)
            ?? throw new ArgumentException($"Metaverse Object Type {metaverseObjectTypeId} not found.", nameof(metaverseObjectTypeId));

        attribute.MetaverseObjectTypes.Add(objectType);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task RemoveAttributeObjectTypeBindingAsync(int attributeId, int metaverseObjectTypeId)
    {
        // AsTracking is required: the Blazor DbContext defaults to NoTracking, so removing an item from the loaded
        // attribute's MetaverseObjectTypes skip-navigation would otherwise be invisible to SaveChanges and the join
        // row would silently survive.
        var attribute = await Repository.Database.MetaverseAttributes
            .AsTracking()
            .Include(a => a.MetaverseObjectTypes)
            .SingleOrDefaultAsync(a => a.Id == attributeId)
            ?? throw new ArgumentException($"Metaverse Attribute {attributeId} not found.", nameof(attributeId));

        var bound = attribute.MetaverseObjectTypes.SingleOrDefault(t => t.Id == metaverseObjectTypeId);
        if (bound == null)
            return; // Idempotent: not bound.

        attribute.MetaverseObjectTypes.Remove(bound);
        await Repository.Database.SaveChangesAsync();
    }
    #endregion

    #region Metaverse Objects
    /// <inheritdoc />
    public async Task<List<Guid>> GetMetaverseObjectIdsOfTypeAsync(int metaverseObjectTypeId) =>
        await Repository.Database.MetaverseObjects
            .AsNoTracking()
            .Where(mvo => mvo.Type.Id == metaverseObjectTypeId)
            .OrderBy(mvo => mvo.Id)
            .Select(mvo => mvo.Id)
            .ToListAsync();

    public async Task<List<MetaverseObject>> GetMetaverseObjectsByIdsNoTrackingAsync(IEnumerable<Guid> ids)
    {
        var idList = ids as IReadOnlyCollection<Guid> ?? ids.ToList();
        if (idList.Count == 0)
            return new List<MetaverseObject>();

        return await Repository.Database.MetaverseObjects
            .AsNoTracking()
            .Include(mvo => mvo.Type)
            .Include(mvo => mvo.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .Where(mvo => idList.Contains(mvo.Id))
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<MetaverseObject>> GetMetaverseObjectsByIdsForUpdateAsync(IEnumerable<Guid> ids)
    {
        var idList = ids as IReadOnlyCollection<Guid> ?? ids.ToList();
        if (idList.Count == 0)
            return new List<MetaverseObject>();

        // Tracked (with the tracker's identity resolution), so shared principals such as each object's
        // MetaverseObjectType materialise once and the graph can be mutated and persisted alongside other
        // tracked loads without attach-time identity conflicts. See the interface doc.
        return await Repository.Database.MetaverseObjects
            .AsTracking()
            .Include(mvo => mvo.Type)
            .Include(mvo => mvo.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .Where(mvo => idList.Contains(mvo.Id))
            .ToListAsync();
    }

    public async Task<Dictionary<Guid, string?>> GetMetaverseObjectDisplayNamesAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0)
            return new Dictionary<Guid, string?>();

        // Deduplicated on the way in, and chunked so a caller naming tens of thousands of objects
        // (a large group's members, say) does not build one unbounded IN list.
        var result = new Dictionary<Guid, string?>();
        foreach (var chunk in ids.Distinct().Chunk(5000))
        {
            var rows = await Repository.Database.MetaverseObjects
                .AsNoTracking()
                .Where(mvo => chunk.Contains(mvo.Id))
                .Select(mvo => new { mvo.Id, mvo.CachedDisplayName })
                .ToListAsync();
            foreach (var row in rows)
                result[row.Id] = row.CachedDisplayName;
        }
        return result;
    }


    public async Task<List<Guid>> GetMetaverseObjectIdsWithScopeReviewPendingAsync(int maxResults)
    {
        // O(transitions) via the partial index on ScopeReviewPending. Ordered by Id for stable paging across
        // successive sync runs that each drain a batch of flagged Metaverse Objects (#892).
        return await Repository.Database.MetaverseObjects
            .AsNoTracking()
            .Where(mvo => mvo.ScopeReviewPending)
            .OrderBy(mvo => mvo.Id)
            .Select(mvo => mvo.Id)
            .Take(maxResults)
            .ToListAsync();
    }

    public async Task<List<MvoReferenceRecallCandidate>> GetMetaverseObjectReferenceRecallCandidatesAsync(
        IReadOnlyCollection<Guid> referencedMetaverseObjectIds)
    {
        if (referencedMetaverseObjectIds.Count == 0)
            return new List<MvoReferenceRecallCandidate>();

        // Raw SQL into a flat DTO (Summary-tier, sync hot path): a burst deletion can have tens of
        // thousands of inbound references and entity materialisation cost is unwarranted here.
        // Rows whose owning Metaverse Object is itself being deleted are excluded: there is nothing
        // to export for a referencing object that is also going away.
        var ids = referencedMetaverseObjectIds.ToArray();
        var candidates = new List<MvoReferenceRecallCandidate>();

        var connection = Repository.Database.Database.GetDbConnection();
        var wasOpen = connection.State == System.Data.ConnectionState.Open;
        if (!wasOpen)
            await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                @"SELECT ""MetaverseObjectId"", ""Id"", ""AttributeId"", ""ReferenceValueId""
                  FROM ""MetaverseObjectAttributeValues""
                  WHERE ""ReferenceValueId"" = ANY(@referencedIds)
                    AND NOT (""MetaverseObjectId"" = ANY(@referencedIds))";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "referencedIds";
            parameter.Value = ids;
            command.Parameters.Add(parameter);

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                candidates.Add(new MvoReferenceRecallCandidate
                {
                    ReferencingMetaverseObjectId = reader.GetGuid(0),
                    AttributeValueId = reader.GetGuid(1),
                    MetaverseAttributeId = reader.GetInt32(2),
                    ReferencedMetaverseObjectId = reader.GetGuid(3)
                });
            }
        }
        finally
        {
            if (!wasOpen)
                await connection.CloseAsync();
        }

        return candidates;
    }

    public async Task<List<MetaverseObjectRecallSummary>> GetMetaverseObjectRecallSummariesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> scopingAttributeIds)
    {
        if (metaverseObjectIds.Count == 0)
            return new List<MetaverseObjectRecallSummary>();

        // Raw SQL into a Summary-tier DTO (sync hot path, #1003): reference recall staging needs the
        // type id (rule routing), display name (Activity reporting) and only the scoping-criteria
        // attribute values - never the full attribute graph a group carries (tens of thousands of
        // member rows for a large group, the dominant cost of the pre-#1003 per-flush loads).
        var ids = metaverseObjectIds.ToArray();
        var summariesById = new Dictionary<Guid, MetaverseObjectRecallSummary>(metaverseObjectIds.Count);

        var connection = Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);

        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                @"SELECT ""Id"", ""TypeId"", ""CachedDisplayName""
                  FROM ""MetaverseObjects""
                  WHERE ""Id"" = ANY(@ids)";
            var idsParameter = command.CreateParameter();
            idsParameter.ParameterName = "ids";
            idsParameter.Value = ids;
            command.Parameters.Add(idsParameter);

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var summary = new MetaverseObjectRecallSummary
                {
                    Id = reader.GetGuid(0),
                    TypeId = reader.GetInt32(1),
                    DisplayName = reader.IsDBNull(2) ? null : reader.GetString(2)
                };
                summariesById[summary.Id] = summary;
            }
        }

        if (scopingAttributeIds.Count == 0 || summariesById.Count == 0)
            return summariesById.Values.ToList();

        // Scalar columns plus the asserted-null marker: exactly what export rule scoping criteria
        // evaluation reads. Reference and binary attributes are not evaluable by scoping criteria.
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                @"SELECT ""MetaverseObjectId"", ""Id"", ""AttributeId"", ""StringValue"", ""IntValue"", ""LongValue"", ""DecimalValue"",
                         ""DateTimeValue"", ""BoolValue"", ""GuidValue"", ""NullValue""
                  FROM ""MetaverseObjectAttributeValues""
                  WHERE ""MetaverseObjectId"" = ANY(@ids) AND ""AttributeId"" = ANY(@attributeIds)";
            var idsParameter = command.CreateParameter();
            idsParameter.ParameterName = "ids";
            idsParameter.Value = ids;
            command.Parameters.Add(idsParameter);
            var attributeIdsParameter = command.CreateParameter();
            attributeIdsParameter.ParameterName = "attributeIds";
            attributeIdsParameter.Value = scopingAttributeIds.ToArray();
            command.Parameters.Add(attributeIdsParameter);

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (!summariesById.TryGetValue(reader.GetGuid(0), out var summary))
                    continue;

                summary.ScopingAttributeValues.Add(new MetaverseObjectAttributeValue
                {
                    Id = reader.GetGuid(1),
                    AttributeId = reader.GetInt32(2),
                    StringValue = reader.IsDBNull(3) ? null : reader.GetString(3),
                    IntValue = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    LongValue = reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    DecimalValue = reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                    DateTimeValue = reader.IsDBNull(7) ? null : DateTimeAttributeValue.ToCanonical(reader.GetDateTime(7)),
                    BoolValue = reader.IsDBNull(8) ? null : reader.GetBoolean(8),
                    GuidValue = reader.IsDBNull(9) ? null : reader.GetGuid(9),
                    NullValue = reader.GetBoolean(10)
                });
            }
        }

        return summariesById.Values.ToList();
    }

    public async Task<int> FlagMetaverseObjectsOfTypeForScopeReviewAsync(int metaverseObjectTypeId)
    {
        // One statement over the type's objects (#1925), on a configuration change rather than on any synchronisation
        // path. Rows already flagged are left untouched: the flag is a boolean, so rewriting them would cost a tuple each
        // and say nothing new. That is safe against a drain that holds some of these rows flagged and goes on to clear
        // them, because the drain's clear looks at the export rules again once it has cleared (see
        // FlagClearedAgainIfExportRulesChangedAsync): the rule this save follows is committed before this statement
        // runs, so a clear that looks after the rule committed re-flags what it cleared, and a clear that looked before
        // it has committed its clear before the rule did, so this statement finds those rows unflagged and flags them.
        var newlyFlagged = await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjects"" SET ""ScopeReviewPending"" = true
              WHERE ""TypeId"" = {0} AND NOT ""ScopeReviewPending""",
            metaverseObjectTypeId);

        // Bring tracked instances into line, as persisted rather than as a pending change, so a later whole-entity
        // save cannot write the old value back. Change detection is suppressed while enumerating: it would attach any
        // untracked graph hanging off a tracked navigation (see src/CLAUDE.md, "Tracker surgery").
        var context = Repository.Database;
        var autoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var flags = context.ChangeTracker.Entries<MetaverseObject>()
                .Where(e => e.State is EntityState.Unchanged or EntityState.Modified &&
                            Equals(e.Property("TypeId").CurrentValue, metaverseObjectTypeId))
                .Select(e => e.Property(mvo => mvo.ScopeReviewPending))
                .ToList();
            foreach (var flag in flags)
            {
                flag.CurrentValue = true;
                flag.OriginalValue = true;
                flag.IsModified = false;
            }
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }

        return newlyFlagged;
    }

    public async Task<int> FlagMetaverseObjectsForScopeReviewAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0)
            return 0;

        // One narrow statement per synchronisation page (#2318), over the objects the page disconnected from a system
        // an export rule provisions to. Unlike the type-wide flag above, a row already flagged is rewritten rather than
        // skipped (#2615): this runs on a synchronisation page, where the drain at the end of the run, or another run's
        // drain, may already hold the object flagged at some row version and be about to clear it. The flag would not
        // change, so a skipped row keeps its version, and the drain's guarded clear (which decides by version) would
        // clear a flag whose new reason the review it ran never saw. Rewriting moves the version, so that clear keeps
        // the flag. The rows written report their new row version: this runs on the worker's context, which may hold
        // these objects tracked, and the xmin concurrency token must move with the row (below).
        const string sql = """
            UPDATE "MetaverseObjects" SET "ScopeReviewPending" = true
            WHERE "Id" = ANY(@ids)
            RETURNING "Id", xmin
            """;

        var idArray = ids.Distinct().ToArray();
        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        var newRowVersions = new Dictionary<Guid, uint>();
        await using (var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection))
        {
            await using var command = new NpgsqlCommand(sql, connection,
                (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction());
            command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = idArray });
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                newRowVersions[reader.GetGuid(0)] = reader.GetFieldValue<uint>(1);
        }

        // Bring tracked instances into line, as persisted rather than as a pending change: the flag, so a later
        // whole-entity save cannot write the old value back, and the row version, so that save's xmin check still
        // matches the row this statement just wrote. Change detection is suppressed while enumerating: it would attach
        // any untracked graph hanging off a tracked navigation (see src/CLAUDE.md, "Tracker surgery").
        var idSet = idArray.ToHashSet();
        var context = Repository.Database;
        var autoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var entries = context.ChangeTracker.Entries<MetaverseObject>()
                .Where(e => e.State is EntityState.Unchanged or EntityState.Modified && idSet.Contains(e.Entity.Id))
                .ToList();
            foreach (var entry in entries)
            {
                var flag = entry.Property(mvo => mvo.ScopeReviewPending);
                flag.CurrentValue = true;
                flag.OriginalValue = true;
                flag.IsModified = false;

                if (newRowVersions.TryGetValue(entry.Entity.Id, out var rowVersion))
                {
                    var xmin = entry.Property(mvo => mvo.xmin);
                    xmin.CurrentValue = rowVersion;
                    xmin.OriginalValue = rowVersion;
                    xmin.IsModified = false;
                }
            }
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }

        return newRowVersions.Count;
    }

    /// <summary>
    /// The CTE every export-rule watermark check shares: whether any export Synchronisation Rule was created or updated
    /// after the instant the run read its rules (<c>@watermark</c>; null when the run read none, in which case any
    /// export rule at all counts). Needs the <c>export</c> and <c>watermark</c> parameters
    /// (<see cref="AddExportRulesChangedParameters"/>).
    /// </summary>
    private const string ExportRulesChangedCte = """
        changed AS (
            SELECT EXISTS (
                SELECT 1 FROM "SyncRules"
                WHERE "Direction" = @export
                  AND (@watermark IS NULL OR COALESCE("LastUpdated", "Created") > @watermark)
            ) AS "Changed"
        )
        """;

    private static void AddExportRulesChangedParameters(NpgsqlCommand command, DateTime? exportRulesReadWatermark)
    {
        command.Parameters.Add(new NpgsqlParameter("export", NpgsqlDbType.Integer) { Value = (int)SyncRuleDirection.Export });
        // Typed, so a null watermark (the run read no export rule) still binds: see src/CLAUDE.md on nullable parameters.
        command.Parameters.Add(new NpgsqlParameter("watermark", NpgsqlDbType.TimestampTz)
            { Value = exportRulesReadWatermark.HasValue ? exportRulesReadWatermark.Value : DBNull.Value });
    }

    public async Task<bool> ClearMetaverseObjectScopeReviewPendingAsync(IReadOnlyDictionary<Guid, uint> seenRowVersions, DateTime? exportRulesReadWatermark)
    {
        if (seenRowVersions.Count == 0)
            return true;

        // Clear once the sync engine has re-evaluated these objects' export scope (#892), unless an export rule was
        // created or updated after the run read its rules (#1925): the run evaluated against rules that no longer
        // stand, and the save that replaced them flagged these objects for review against the new ones. The check and
        // the clear are one statement, so a rule saved at any moment is either seen here (nothing is cleared) or
        // commits after it. A data-modifying CTE always runs, whether or not the outer query reads it.
        //
        // "Commits after it" is not enough on its own, because the statement checks on the snapshot it took when it
        // started: a rule can commit after that snapshot and before this statement commits, and the rule's own flagging
        // statement skips an object that is still flagged. The clear would then take the flag the rule meant to leave.
        // So a clear that cleared anything looks again once it has committed (FlagClearedAgainIfExportRulesChangedAsync).
        //
        // Each object is cleared only where its xmin still equals the version the run read when it loaded it (#2615). A
        // row whose xmin has moved was written since: a sign-in refreshing a person's profile, say, which flags the
        // object again and records what it changed, none of which this run's evaluation saw. Leaving that row flagged
        // is fail-safe; the next run reviews it. The flag and the record of what changed outside synchronisation are
        // cleared together, because the review has delivered both. The clear never waits for a row lock (SKIP LOCKED):
        // a row another transaction holds is being written, which will move its row version, so skipping it is the
        // guard's own outcome, and waiting could deadlock against a concurrent synchronisation's bulk update. Locking in
        // Id order keeps the statement's own lock order deterministic.
        const string sql = "WITH " + ExportRulesChangedCte + """
            ,
            c AS (
                SELECT * FROM unnest(@ids, @seenRowVersions) AS c("Id", "SeenRowVersion")
            ),
            locked AS (
                SELECT mvo."Id"
                FROM "MetaverseObjects" AS mvo
                JOIN c ON mvo."Id" = c."Id"
                WHERE mvo.xmin = c."SeenRowVersion"
                  AND NOT (SELECT "Changed" FROM changed)
                ORDER BY mvo."Id"
                FOR NO KEY UPDATE OF mvo SKIP LOCKED
            ),
            cleared AS (
                UPDATE "MetaverseObjects" AS mvo
                SET "ScopeReviewPending" = false, "UnsynchronisedChangesJson" = NULL
                FROM locked
                WHERE mvo."Id" = locked."Id"
                RETURNING mvo."Id", mvo.xmin
            )
            SELECT changed."Changed", cleared."Id", cleared.xmin
            FROM changed LEFT JOIN cleared ON true
            """;

        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        var changed = false;
        var clearedRowVersions = new Dictionary<Guid, uint>();
        var reflaggedRowVersions = new Dictionary<Guid, uint>();
        await using (var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection))
        {
            await using (var command = new NpgsqlCommand(sql, connection,
                (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction()))
            {
                AddExportRulesChangedParameters(command, exportRulesReadWatermark);
                command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = seenRowVersions.Keys.ToArray() });
                command.Parameters.Add(new NpgsqlParameter("seenRowVersions", NpgsqlDbType.Array | NpgsqlDbType.Xid) { Value = seenRowVersions.Values.ToArray() });

                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    changed = reader.GetBoolean(0);
                    if (!reader.IsDBNull(1))
                        clearedRowVersions[reader.GetGuid(1)] = reader.GetFieldValue<uint>(2);
                }
            }

            if (!changed && clearedRowVersions.Count > 0)
                (changed, reflaggedRowVersions) = await FlagClearedAgainIfExportRulesChangedAsync(
                    connection, clearedRowVersions.Keys.ToArray(), exportRulesReadWatermark);
        }

        AlignTrackedMetaverseObjectsWithScopeReviewClear(clearedRowVersions, reflaggedRowVersions);
        return !changed;
    }

    public async Task<int> ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(IReadOnlyCollection<int> coveredMetaverseObjectTypeIds, DateTime? exportRulesReadWatermark)
    {
        // One statement over every flagged object whose type no enabled export rule covers (#2615), guarded as the
        // batch clear above is: nothing is cleared once an export rule has been created or updated since the run read
        // its rules, because that change flagged the objects for review against the rules as they now stand and may be
        // the rule that covers their type; and a clear that cleared anything looks again once it has committed, for the
        // reason given there (FlagClearedAgainIfExportRulesChangedAsync). The partial index on ScopeReviewPending keeps
        // the scan O(flagged). The record of what changed outside synchronisation goes with the flag: with no enabled
        // export rule covering the object, there is nothing to deliver it to.
        //
        // Locks are taken in Id order and never waited for (SKIP LOCKED), as in the batch clear: a row another
        // transaction holds is being written, and a skipped flag is simply cleared by a later run. The cleared rows are
        // returned with their new row versions, for the second look and for any tracked instance.
        const string sql = "WITH " + ExportRulesChangedCte + """
            ,
            locked AS (
                SELECT mvo."Id"
                FROM "MetaverseObjects" AS mvo
                WHERE mvo."ScopeReviewPending"
                  AND NOT (mvo."TypeId" = ANY(@coveredTypeIds))
                  AND NOT (SELECT "Changed" FROM changed)
                ORDER BY mvo."Id"
                FOR NO KEY UPDATE OF mvo SKIP LOCKED
            ),
            cleared AS (
                UPDATE "MetaverseObjects" AS mvo
                SET "ScopeReviewPending" = false, "UnsynchronisedChangesJson" = NULL
                FROM locked
                WHERE mvo."Id" = locked."Id"
                RETURNING mvo."Id", mvo.xmin
            )
            SELECT "Id", xmin FROM cleared
            """;

        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        var clearedRowVersions = new Dictionary<Guid, uint>();
        var reflaggedRowVersions = new Dictionary<Guid, uint>();
        var changed = false;
        await using (var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection))
        {
            await using (var command = new NpgsqlCommand(sql, connection,
                (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction()))
            {
                AddExportRulesChangedParameters(command, exportRulesReadWatermark);
                command.Parameters.Add(new NpgsqlParameter("coveredTypeIds", NpgsqlDbType.Array | NpgsqlDbType.Integer)
                    { Value = coveredMetaverseObjectTypeIds.ToArray() });

                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    clearedRowVersions[reader.GetGuid(0)] = reader.GetFieldValue<uint>(1);
            }

            if (clearedRowVersions.Count > 0)
                (changed, reflaggedRowVersions) = await FlagClearedAgainIfExportRulesChangedAsync(
                    connection, clearedRowVersions.Keys.ToArray(), exportRulesReadWatermark);
        }

        AlignTrackedMetaverseObjectsWithScopeReviewClear(clearedRowVersions, reflaggedRowVersions);

        // What is left cleared: everything the clear cleared, unless the second look found an export rule saved under
        // it, in which case every one of those objects was flagged again.
        return changed ? 0 : clearedRowVersions.Count;
    }

    /// <summary>
    /// The second look both clears take once their clearing statement has committed (#2615): checks the export rules
    /// against the same watermark again and, if a rule has been created or updated since the run read its rules,
    /// flags exactly the objects just cleared again. The clearing statement checked on the snapshot it took when it
    /// started, so a rule committed after that snapshot and before the statement committed was invisible to it, and
    /// that rule's own flagging statement (which skips an object still flagged) cannot have flagged these objects
    /// either. Without this look the clear would lose the flag the rule meant to leave.
    /// <para>
    /// Complete because the rule's save commits the rule first and flags second. If the rule committed before this
    /// statement's snapshot, this look sees it and flags the objects again. If it committed after, its own flagging
    /// statement runs later still, so it runs after the clear committed and finds these objects unflagged, so it flags
    /// them. Either way the objects end flagged, whichever side of this look the rule lands on.
    /// </para>
    /// <para>
    /// Only the flag is restored; the record of what changed outside synchronisation stays cleared, because the review
    /// that ran delivered it (the clear is exactly the claim that the review is done). The next run reviews the
    /// objects against the rule as it now stands. Unlike the clears, this statement waits for any row lock rather than
    /// skipping the row: a re-flag that skipped an object would silently lose its review. Locks are taken in Id order,
    /// as the clears take them, to keep the wait short of a deadlock; a deadlock, if one still came, fails the run
    /// loudly rather than losing a flag.
    /// </para>
    /// </summary>
    /// <param name="connection">The open connection the clear ran on.</param>
    /// <param name="clearedIds">The objects the clear cleared; the statement never touches any other.</param>
    /// <param name="exportRulesReadWatermark">The same watermark the clear checked.</param>
    /// <returns>
    /// Whether an export rule has changed since the watermark, and, when it has, each object flagged again with the
    /// row version it now has.
    /// </returns>
    private async Task<(bool Changed, Dictionary<Guid, uint> RowVersions)> FlagClearedAgainIfExportRulesChangedAsync(
        NpgsqlConnection connection, IReadOnlyCollection<Guid> clearedIds, DateTime? exportRulesReadWatermark)
    {
        const string sql = "WITH " + ExportRulesChangedCte + """
            ,
            targets AS (
                SELECT mvo."Id"
                FROM "MetaverseObjects" AS mvo
                WHERE mvo."Id" = ANY(@clearedIds)
                  AND (SELECT "Changed" FROM changed)
                ORDER BY mvo."Id"
                FOR NO KEY UPDATE OF mvo
            ),
            reflagged AS (
                UPDATE "MetaverseObjects" AS mvo
                SET "ScopeReviewPending" = true
                FROM targets
                WHERE mvo."Id" = targets."Id"
                RETURNING mvo."Id", mvo.xmin
            )
            SELECT changed."Changed", reflagged."Id", reflagged.xmin
            FROM changed LEFT JOIN reflagged ON true
            """;

        var changed = false;
        var rowVersions = new Dictionary<Guid, uint>();
        await using var command = new NpgsqlCommand(sql, connection,
            (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction());
        AddExportRulesChangedParameters(command, exportRulesReadWatermark);
        command.Parameters.Add(new NpgsqlParameter("clearedIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = clearedIds.ToArray() });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            changed = reader.GetBoolean(0);
            if (!reader.IsDBNull(1))
                rowVersions[reader.GetGuid(1)] = reader.GetFieldValue<uint>(2);
        }

        return (changed, rowVersions);
    }

    /// <summary>
    /// Brings tracked Metaverse Objects into line with a raw clear (src/CLAUDE.md, "Raw SQL Writes Must Fix Up or Detach
    /// Tracked Instances"), as persisted rather than as pending changes: the flag and the record of unsynchronised
    /// changes, so a later whole-entity save cannot write them back, and the row version, so that save's xmin check
    /// still matches the row the clear (or the second look that flagged it again) just wrote. Change detection is
    /// suppressed while enumerating: it would attach any untracked graph hanging off a tracked navigation (see
    /// src/CLAUDE.md, "Tracker surgery").
    /// </summary>
    /// <param name="clearedRowVersions">Each Metaverse Object the clear wrote, with the row version it then had.</param>
    /// <param name="reflaggedRowVersions">
    /// Each of those the second look then flagged again, with the row version it now has; such an object is flagged and
    /// its record of changes stays cleared.
    /// </param>
    private void AlignTrackedMetaverseObjectsWithScopeReviewClear(
        IReadOnlyDictionary<Guid, uint> clearedRowVersions, IReadOnlyDictionary<Guid, uint> reflaggedRowVersions)
    {
        if (clearedRowVersions.Count == 0)
            return;

        var context = Repository.Database;
        var autoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var entries = context.ChangeTracker.Entries<MetaverseObject>()
                .Where(e => e.State is EntityState.Unchanged or EntityState.Modified && clearedRowVersions.ContainsKey(e.Entity.Id))
                .ToList();
            foreach (var entry in entries)
            {
                var flaggedAgain = reflaggedRowVersions.TryGetValue(entry.Entity.Id, out var reflaggedRowVersion);

                var flag = entry.Property(mvo => mvo.ScopeReviewPending);
                flag.CurrentValue = flaggedAgain;
                flag.OriginalValue = flaggedAgain;
                flag.IsModified = false;

                var changes = entry.Property(mvo => mvo.UnsynchronisedChangesJson);
                changes.CurrentValue = null;
                changes.OriginalValue = null;
                changes.IsModified = false;

                var rowVersion = flaggedAgain ? reflaggedRowVersion : clearedRowVersions[entry.Entity.Id];
                var xmin = entry.Property(mvo => mvo.xmin);
                xmin.CurrentValue = rowVersion;
                xmin.OriginalValue = rowVersion;
                xmin.IsModified = false;
            }
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }
    }

    public async Task MarkMetaverseObjectsScopeEvaluatedAsync(IReadOnlyCollection<Guid> evaluatedIds, IReadOnlyCollection<Guid> flaggedIds, DateTime nowUtc)
    {
        if (evaluatedIds.Count == 0)
            return;

        // Single bulk UPDATE over O(transitions) rows on the reconciler schedule (#892). ScopeReviewPending is set
        // for flagged ids and an existing flag is kept: another rule's sweep, or a configuration change (#1925), may
        // have raised it, and this rule finding the object in agreement with its own scope says nothing about theirs.
        // The synchronisation that re-evaluates the object clears it. LastScopeEvaluatedAt advances for every
        // evaluated object.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjects""
              SET ""LastScopeEvaluatedAt"" = {2},
                  ""ScopeReviewPending"" = ""ScopeReviewPending"" OR (""Id"" = ANY({1}))
              WHERE ""Id"" = ANY({0})",
            evaluatedIds.ToArray(), flaggedIds.ToArray(), nowUtc);
    }

    public async Task<MetaverseObject?> GetMetaverseObjectAsync(Guid id)
    {
        return await Repository.Database.MetaverseObjects.
            AsSplitQuery(). // Use split query to avoid cartesian explosion from multiple collection includes
            Include(mo => mo.Type).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.Attribute).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.ReferenceValue).
            ThenInclude(rv => rv!.AttributeValues.Where(rvav => rvav.Attribute.Name == Constants.BuiltInAttributes.DisplayName)).
            ThenInclude(rvav => rvav.Attribute).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.ReferenceValue).
            ThenInclude(rv => rv!.Type).
            SingleOrDefaultAsync(mo => mo.Id == id);
    }

    /// <summary>
    /// As <see cref="GetMetaverseObjectAsync"/>, but additionally eager-loads the per-value Attribute
    /// Priority provenance navigations (the contributing Connected System and Synchronisation Rule),
    /// plus the joined Connected System Object references that JIM.Web's MetaverseObjectDto's
    /// ConnectedSystemObjects mapping needs (#1606): each joined object's Connected System,
    /// and just enough of its Attribute Values to resolve <see cref="ConnectedSystemObject.NameOrId"/>
    /// (the ranked naming attributes, plus the external id and secondary external id values). This is a
    /// deliberately separate, heavier retrieval for the single-object read paths (the REST API and
    /// Metaverse Object views) that surface provenance. The base <see cref="GetMetaverseObjectAsync"/>
    /// is on the synchronisation join hot path (the matched Metaverse Object loaded per joining CSO
    /// during sync); the sync engine reads provenance via the FK scalars (ContributedBySyncRuleId), never
    /// these navigations, so it must not pay for the extra split-query round-trips these includes add.
    /// </summary>
    public async Task<MetaverseObject?> GetMetaverseObjectWithProvenanceAsync(Guid id)
    {
        // Lowered once so the filtered include below can Contains() against it; kept in step with
        // ObjectNaming.ConnectedSystemNameAttributes rather than hand-copied (#1606).
        var connectedSystemNameAttributesLower = ObjectNaming.ConnectedSystemNameAttributes.
            Select(name => name.ToLower()).
            ToList();

        return await Repository.Database.MetaverseObjects.
            AsSplitQuery(). // Use split query to avoid cartesian explosion from multiple collection includes
            Include(mo => mo.Type).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.Attribute).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.ReferenceValue).
            ThenInclude(rv => rv!.AttributeValues.Where(rvav => rvav.Attribute.Name == Constants.BuiltInAttributes.DisplayName)).
            ThenInclude(rvav => rvav.Attribute).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.ReferenceValue).
            ThenInclude(rv => rv!.Type).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.ContributedBySystem).
            Include(mo => mo.AttributeValues).
            ThenInclude(av => av.ContributedBySyncRule).
            Include(mo => mo.ConnectedSystemObjects).
            ThenInclude(cso => cso.ConnectedSystem).
            // ExternalIdAttributeValue/SecondaryExternalIdAttributeValue on ConnectedSystemObject are
            // [NotMapped] computed properties resolved from AttributeValues by AttributeId, not real
            // navigations, so they cannot be Include()d directly; the filter below loads the underlying
            // rows those properties (and Name, via the ranked naming attributes) resolve from, bounding
            // the load to at most a handful of values per joined object rather than its full graph.
            // Matched via the value's own Attribute.IsExternalId/IsSecondaryExternalId flags rather than
            // comparing against the parent cso's ExternalIdAttributeId/SecondaryExternalIdAttributeId
            // scalars (equivalent per the flags' own contract: ConnectedSystemObject.ExternalIdAttributeId
            // is always the id of the object type's IsExternalId attribute), because a filtered Include's
            // predicate cannot correlate back to the parent entity: EF cannot translate a reference to
            // "cso" from inside cso.AttributeValues.Where(...).
            Include(mo => mo.ConnectedSystemObjects).
            ThenInclude(cso => cso.AttributeValues.Where(av =>
                connectedSystemNameAttributesLower.Contains(av.Attribute.Name.ToLower()) ||
                av.Attribute.IsExternalId ||
                av.Attribute.IsSecondaryExternalId)).
            ThenInclude(av => av.Attribute).
            SingleOrDefaultAsync(mo => mo.Id == id);
    }

    private const int CappedMvaLimit = 10;

    /// <inheritdoc />
    public async Task<(MvoChangeInitiatorSummary? Earliest, MvoChangeInitiatorSummary? Latest)> GetMetaverseObjectChangeInitiatorsAsync(Guid metaverseObjectId)
    {
        var changeQuery = Repository.Database.Set<MetaverseObjectChange>()
            .AsNoTracking()
            .Where(c => c.MetaverseObjectId == metaverseObjectId);
        return await LoadChangeInitiatorsAsync(changeQuery);
    }

    /// <summary>
    /// The initiators of the earliest and latest of the given changes: Created By and Last Updated By, wherever they
    /// are shown, so the portal and the REST API cannot disagree.
    /// </summary>
    private static async Task<(MvoChangeInitiatorSummary? Earliest, MvoChangeInitiatorSummary? Latest)> LoadChangeInitiatorsAsync(
        IQueryable<MetaverseObjectChange> changeQuery)
    {
        var earliest = await changeQuery
            .OrderBy(c => c.ChangeTime)
            .Select(c => new MvoChangeInitiatorSummary
            {
                ChangeTime = c.ChangeTime,
                InitiatedByType = c.InitiatedByType,
                InitiatedById = c.InitiatedById,
                InitiatedByName = c.InitiatedByName
            })
            .FirstOrDefaultAsync();
        if (earliest == null)
            return (null, null);

        var latest = await changeQuery
            .OrderByDescending(c => c.ChangeTime)
            .Select(c => new MvoChangeInitiatorSummary
            {
                ChangeTime = c.ChangeTime,
                InitiatedByType = c.InitiatedByType,
                InitiatedById = c.InitiatedById,
                InitiatedByName = c.InitiatedByName
            })
            .FirstOrDefaultAsync();
        return (earliest, latest);
    }

    public async Task<MvoDetailResult?> GetMetaverseObjectDetailAsync(Guid id, MvoAttributeLoadStrategy loadStrategy)
    {
        // CappedMva strategy: load the MVO shell only. Change history is intentionally NOT
        // eager-loaded here; the original Include chain dominated the page load (~1.5s on
        // chatty groups). Change rows are paged separately via GetMvoChangeHistoryAsync.
        MetaverseObject? entity;
        using (ActivitySource.StartActivity("Mvo.LoadShell"))
        {
            entity = await Repository.Database.MetaverseObjects
                .Include(mo => mo.Type)
                .SingleOrDefaultAsync(mo => mo.Id == id);
        }

        if (entity == null)
            return null;

        // Total change-history count, surfaced on the result so the UI can render a badge
        // without eager-loading the change rows themselves.
        int changeCount;
        MvoChangeInitiatorSummary? earliestInitiator = null;
        MvoChangeInitiatorSummary? latestInitiator = null;
        using (ActivitySource.StartActivity("Mvo.LoadChangeCountAndInitiators"))
        {
            var changeQuery = Repository.Database.Set<MetaverseObjectChange>()
                .AsNoTracking()
                .Where(c => c.MetaverseObjectId == id);

            changeCount = await changeQuery.CountAsync();
            if (changeCount > 0)
                (earliestInitiator, latestInitiator) = await LoadChangeInitiatorsAsync(changeQuery);
        }

        // Joined Connected System Object count, for the Connections tab's badge (#1519): a count only,
        // the tab loads the objects themselves when it is opened.
        int connectorCount;
        using (ActivitySource.StartActivity("Mvo.LoadConnectorCount"))
        {
            connectorCount = await Repository.Database.ConnectedSystemObjects
                .AsNoTracking()
                .CountAsync(cso => cso.MetaverseObjectId == id);
        }

        // Step 2: Get per-attribute value counts and pluralities for this MVO, in one pass over its values
        Dictionary<string, int> totalCounts;
        List<int> singleValuedAttributeIds;
        List<int> multiValuedAttributeIds;
        using (ActivitySource.StartActivity("Mvo.LoadAttributeCounts"))
        {
            var attributeValueCounts = await Repository.Database.Set<MetaverseObjectAttributeValue>()
                .Where(av => EF.Property<Guid>(av, "MetaverseObjectId") == id)
                .GroupBy(av => new { av.AttributeId, av.Attribute.Name, av.Attribute.AttributePlurality })
                .Select(g => new { g.Key.AttributeId, g.Key.Name, g.Key.AttributePlurality, Count = g.Count() })
                .ToListAsync();

            totalCounts = attributeValueCounts
                .GroupBy(x => x.Name)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
            singleValuedAttributeIds = attributeValueCounts
                .Where(a => a.AttributePlurality != AttributePlurality.MultiValued)
                .Select(a => a.AttributeId)
                .ToList();
            multiValuedAttributeIds = attributeValueCounts
                .Where(a => a.AttributePlurality == AttributePlurality.MultiValued)
                .Select(a => a.AttributeId)
                .ToList();
        }

        // Step 3: Load SVA values (all of them) and MVA values (capped). Named by attribute id rather than by excluding
        // the multi-valued ones, so the (object, attribute) index serves the read without visiting a large group's members.
        List<MetaverseObjectAttributeValue> svaValues;
        using (var svaSpan = ActivitySource.StartActivity("Mvo.LoadSvaValues"))
        {
            svaValues = await Repository.Database.Set<MetaverseObjectAttributeValue>()
                .AsNoTracking()
                .Where(av => EF.Property<Guid>(av, "MetaverseObjectId") == id && singleValuedAttributeIds.Contains(av.AttributeId))
                .Include(av => av.Attribute)
                .ToListAsync();
            svaSpan?.SetTag("count", svaValues.Count);
        }

        var cappedMvaValues = new List<MetaverseObjectAttributeValue>();
        using (var mvaSpan = ActivitySource.StartActivity("Mvo.LoadCappedMvaValues"))
        {
            mvaSpan?.SetTag("attributeCount", multiValuedAttributeIds.Count);
            mvaSpan?.SetTag("cap", CappedMvaLimit);
            foreach (var attrId in multiValuedAttributeIds)
            {
                using var iterSpan = ActivitySource.StartActivity("Mvo.LoadCappedMvaValues.Attribute");
                iterSpan?.SetTag("attributeId", attrId);
                var values = await Repository.Database.MetaverseObjectValuesOf(id)
                    .AsNoTracking()
                    .Where(av => av.AttributeId == attrId)
                    .OrderBy(av => av.Id)
                    .Take(CappedMvaLimit)
                    .Include(av => av.Attribute)
                    .ToListAsync();
                iterSpan?.SetTag("returned", values.Count);

                cappedMvaValues.AddRange(values);
            }
        }

        // Combine and attach to entity
        entity.AttributeValues = new(svaValues.Concat(cappedMvaValues));
        using (ActivitySource.StartActivity("Mvo.LoadReferencedObjects"))
            await AttachReferencedMetaverseObjectsAsync(entity.AttributeValues);

        return new MvoDetailResult
        {
            MetaverseObject = entity,
            AttributeValueTotalCounts = totalCounts,
            ChangeCount = changeCount,
            ConnectorCount = connectorCount,
            EarliestChangeInitiator = earliestInitiator,
            LatestChangeInitiator = latestInitiator
        };
    }

    /// <summary>
    /// The one projection from a Metaverse Object change row to the change-history shape, shared by object change history
    /// and an Activity item's changes (#2033) so the two can never describe a change differently. Flat: no Includes; EF
    /// generates the joins from the Select. It describes the change alone: every caller passes what it reads to
    /// <see cref="CompleteChangeHistoryAsync"/>, which adds the attributes changed and their values.
    /// </summary>
    private Expression<Func<MetaverseObjectChange, MvoChangeHistoryDto>> MvoChangeHistoryProjection => BuildMvoChangeHistoryProjection(Repository.Database);

    private static Expression<Func<MetaverseObjectChange, MvoChangeHistoryDto>> BuildMvoChangeHistoryProjection(JimDbContext database) =>
        c => new MvoChangeHistoryDto
        {
            Id = c.Id,
            ChangeType = c.ChangeType,
            ChangeTime = c.ChangeTime,
            InitiatedByType = c.InitiatedByType,
            InitiatedById = c.InitiatedById,
            InitiatedByName = c.InitiatedByName,
            ChangeInitiatorType = c.ChangeInitiatorType,
            SyncRuleId = c.SyncRuleId,
            SyncRuleName = c.SyncRuleName,
            ActivityRunProfileExecutionItemId = c.ActivityRunProfileExecutionItemId,
            ActivityId = c.ActivityId,
            // The item keeps its object's id after the object is deleted (#2669); the history names the object only while
            // it is there, so nothing links to one that has gone. Its external id below is the item's own record.
            CsoId = c.ActivityRunProfileExecutionItem != null
                    && database.ConnectedSystemObjects.Any(cso => cso.Id == c.ActivityRunProfileExecutionItem.ConnectedSystemObjectId)
                ? c.ActivityRunProfileExecutionItem.ConnectedSystemObjectId
                : null,
            CsoExternalId = c.ActivityRunProfileExecutionItem != null ? c.ActivityRunProfileExecutionItem.ExternalIdSnapshot : null,
            ConnectedSystemId = c.ActivityRunProfileExecutionItem != null && c.ActivityRunProfileExecutionItem.Activity != null
                ? c.ActivityRunProfileExecutionItem.Activity.ConnectedSystemId
                : null,
            ConnectedSystemName = c.ActivityRunProfileExecutionItem != null && c.ActivityRunProfileExecutionItem.Activity != null
                ? c.ActivityRunProfileExecutionItem.Activity.TargetContext
                : null,
            RunProfileName = c.ActivityRunProfileExecutionItem != null && c.ActivityRunProfileExecutionItem.Activity != null
                ? c.ActivityRunProfileExecutionItem.Activity.TargetName
                : null,
            ConnectedSystemRunType = c.ActivityRunProfileExecutionItem != null && c.ActivityRunProfileExecutionItem.Activity != null
                ? c.ActivityRunProfileExecutionItem.Activity.ConnectedSystemRunType
                : (ConnectedSystemRunType?)null
        };

    public async Task<(List<MvoChangeHistoryDto> Items, int TotalCount)> GetMvoChangeHistoryAsync(Guid metaverseObjectId, int page, int pageSize)
    {
        if (page < 1)
            page = 1;
        if (pageSize < 1)
            pageSize = 1;

        using var span = ActivitySource.StartActivity("Mvo.LoadChangeHistoryPage");
        span?.SetTag("page", page);
        span?.SetTag("pageSize", pageSize);

        // Run count and page in parallel; both hit the same indexed FK column, so the cost is
        // dominated by the page projection rather than the aggregate.
        var baseQuery = Repository.Database.Set<MetaverseObjectChange>()
            .AsNoTracking()
            .Where(c => c.MetaverseObjectId == metaverseObjectId);

        var totalCount = await baseQuery.CountAsync();
        if (totalCount == 0)
            return (new List<MvoChangeHistoryDto>(), 0);

        var items = await baseQuery
            .OrderByDescending(c => c.ChangeTime)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(MvoChangeHistoryProjection)
            .ToListAsync();

        await CompleteChangeHistoryAsync(items);

        span?.SetTag("returned", items.Count);
        span?.SetTag("totalCount", totalCount);
        return (items, totalCount);
    }

    /// <inheritdoc />
    public async Task<MvoChangeHistoryDto?> GetMvoChangeForExecutionItemAsync(Guid runProfileExecutionItemId)
    {
        // At most one: the change's Run Profile Execution Item foreign key is unique.
        var change = await Repository.Database.Set<MetaverseObjectChange>()
            .AsNoTracking()
            .Where(c => c.ActivityRunProfileExecutionItemId == runProfileExecutionItemId)
            .Select(MvoChangeHistoryProjection)
            .SingleOrDefaultAsync();
        if (change == null)
            return null;

        await CompleteChangeHistoryAsync([change]);
        return change;
    }

    /// <summary>
    /// Completes changes read through <see cref="MvoChangeHistoryProjection"/>: adds the attributes each changed with
    /// their values, and resolves each value's contributing Connected System.
    /// </summary>
    private async Task CompleteChangeHistoryAsync(List<MvoChangeHistoryDto> items)
    {
        await LoadAttributeChangesAsync(items);
        await ResolveChangeValueContributingSystemsAsync(items);
    }

    /// <summary>
    /// Fills in the attributes each change touched, with each attribute's first values and how many it has in all. Capped
    /// as the detail loads cap an object's values (#2498): a large group's change carries one value change per member, and
    /// the rest are read a window at a time. A reference to an object no longer held reads as none (#2669).
    /// </summary>
    /// <remarks>
    /// Read apart from the changes, never as collections of their projection: EF Core translates the cap and the reference
    /// lookups there to rankings of whole tables, which took half a minute a window with a million objects (#3444).
    /// </remarks>
    private async Task LoadAttributeChangesAsync(IReadOnlyCollection<MvoChangeHistoryDto> changes)
    {
        if (changes.Count == 0)
            return;

        var changeIds = changes.Select(c => c.Id).ToList();
        var attributeChanges = await Repository.Database.Set<MetaverseObjectChangeAttribute>()
            .AsNoTracking()
            .Where(ac => changeIds.Contains(ac.MetaverseObjectChange.Id))
            .OrderBy(ac => ac.AttributeName)
            .ThenBy(ac => ac.Id)
            .Select(ac => new
            {
                ac.Id,
                ChangeId = ac.MetaverseObjectChange.Id,
                Change = new MvoAttributeChangeDto
                {
                    AttributeName = ac.AttributeName,
                    AttributeType = ac.AttributeType,
                    // The name, type and plurality are the row's own copies (#2936), so a deleted attribute's history
                    // reads as it did while it was there. The attribute is named by plain id (#2931), and its id is
                    // given only while it is still there, so nothing links to an attribute that has gone.
                    AttributePlurality = ac.AttributePlurality,
                    AttributeId = Repository.Database.MetaverseAttributes
                        .Where(attribute => attribute.Id == ac.AttributeId)
                        .Select(attribute => (int?)attribute.Id)
                        .FirstOrDefault(),
                    ValueChangeTotal = ac.ValueChanges.Count()
                }
            })
            .ToListAsync();

        var connection = Repository.Database.Database.GetDbConnection();
        await using (var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection))
        {
            var valueIds = await ChangeValueRowsSql.ReadFirstValueIdsAsync(connection, ChangeValueRowsSql.MetaverseObject,
                attributeChanges.Select(ac => ac.Id).ToList(), CappedMvaLimit);
            var values = await ReadMvoChangeValueDetailsAsync(connection, valueIds.Values.SelectMany(ids => ids).ToArray());
            foreach (var attributeChange in attributeChanges)
                attributeChange.Change.ValueChanges = valueIds.GetValueOrDefault(attributeChange.Id, [])
                    .Where(values.ContainsKey)
                    .Select(id => values[id].Value)
                    .ToList();
        }

        var attributeChangesByChange = attributeChanges.ToLookup(ac => ac.ChangeId, ac => ac.Change);
        foreach (var change in changes)
            change.AttributeChanges = attributeChangesByChange[change.Id].ToList();
    }

    /// <summary>
    /// Resolves the contributing Connected System for each value change's Synchronisation Rule snapshot (#399:
    /// the Changes tab Source column). <see cref="MetaverseObjectChangeAttributeValue"/> retains no
    /// <c>ContributedBySystemId</c> of its own, so the system is looked up from the still-live rule; a rule the
    /// change row no longer references (nulled on deletion) resolves to no system, which
    /// <see cref="Core.DTOs.ProvenanceLogic.ResolveChangeValueOrigin"/> reads as "rule deleted" rather than "no
    /// contributor". One lookup for the whole page, not one per value.
    /// </summary>
    private Task ResolveChangeValueContributingSystemsAsync(List<MvoChangeHistoryDto> items) =>
        ResolveChangeValueContributingSystemsAsync(items.SelectMany(i => i.AttributeChanges).SelectMany(ac => ac.ValueChanges));

    /// <summary>
    /// Resolves the contributing Connected System for each of the given value changes; see the overload above. Shared
    /// with the window reads over a change's values (#2498), so a value names its source the same way in both.
    /// </summary>
    private async Task ResolveChangeValueContributingSystemsAsync(IEnumerable<MvoValueChangeDto> values)
    {
        var valueChanges = values
            .Where(vc => vc.ContributedBySyncRuleId.HasValue)
            .ToList();

        if (valueChanges.Count == 0)
            return;

        var ruleIds = valueChanges.Select(vc => vc.ContributedBySyncRuleId!.Value).Distinct().ToList();
        var ruleSystems = await Repository.Database.SyncRules
            .AsNoTracking()
            .Where(r => ruleIds.Contains(r.Id))
            .Select(r => new { r.Id, r.ConnectedSystemId, ConnectedSystemName = r.ConnectedSystem.Name })
            .ToDictionaryAsync(x => x.Id, x => (x.ConnectedSystemId, x.ConnectedSystemName));

        foreach (var valueChange in valueChanges.Where(vc => ruleSystems.ContainsKey(vc.ContributedBySyncRuleId!.Value)))
        {
            var system = ruleSystems[valueChange.ContributedBySyncRuleId!.Value];
            valueChange.ContributedBySystemId = system.ConnectedSystemId;
            valueChange.ContributedBySystemName = system.ConnectedSystemName;
        }
    }

    /// <inheritdoc />
    public async Task<List<MetaverseObjectAttributeValue>> GetMetaverseObjectAttributeValuesAsync(Guid metaverseObjectId, IReadOnlyCollection<int> attributeIds)
    {
        if (attributeIds.Count == 0)
            return [];

        var attributeIdList = attributeIds.ToList();

        // Unordered, as synchronisation's own loads are: scoping compares an attribute's first value as the database
        // returns it (#1923).
        var rows = await Repository.Database.MetaverseObjectAttributeValues
            .AsNoTracking()
            .Where(av => av.MetaverseObject.Id == metaverseObjectId && attributeIdList.Contains(av.AttributeId))
            .Select(av => new
            {
                av.Id,
                av.AttributeId,
                av.StringValue,
                av.IntValue,
                av.LongValue,
                av.DecimalValue,
                av.DateTimeValue,
                av.BoolValue,
                av.GuidValue,
                av.NullValue
            })
            .ToListAsync();

        return rows.Select(r => new MetaverseObjectAttributeValue
        {
            Id = r.Id,
            AttributeId = r.AttributeId,
            StringValue = r.StringValue,
            IntValue = r.IntValue,
            LongValue = r.LongValue,
            DecimalValue = r.DecimalValue,
            DateTimeValue = BulkSqlHelpers.CanonicalDate(r.DateTimeValue),
            BoolValue = r.BoolValue,
            GuidValue = r.GuidValue,
            NullValue = r.NullValue
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, string>> GetExistingMetaverseObjectTypePluralNamesAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        if (metaverseObjectIds.Count == 0)
            return [];

        return await Repository.Database.MetaverseObjects
            .AsNoTracking()
            .Where(mvo => metaverseObjectIds.Contains(mvo.Id))
            .Select(mvo => new { mvo.Id, mvo.Type.PluralName })
            .ToDictionaryAsync(mvo => mvo.Id, mvo => mvo.PluralName);
    }

    public async Task<MetaverseObjectHeader?> GetMetaverseObjectHeaderAsync(Guid id)
    {
        // A header projects the object's own row and its type, and nothing it holds (#2498). It is named from
        // CachedDisplayName, which the same naming policy keeps as its attribute values would give: reading those values
        // instead meant reading every member of a large group, and each member's Display Name, to name one object.
        return await Repository.Database.MetaverseObjects
            .AsNoTracking()
            .Where(mo => mo.Id == id)
            .Select(mo => new MetaverseObjectHeader
            {
                Id = mo.Id,
                Created = mo.Created,
                LastUpdated = mo.LastUpdated,
                Status = mo.Status,
                ScopeReviewPending = mo.ScopeReviewPending,
                TypeId = mo.Type.Id,
                TypeName = mo.Type.Name,
                TypePluralName = mo.Type.PluralName,
                CachedDisplayName = mo.CachedDisplayName
            })
            .SingleOrDefaultAsync();
    }

    #region value provenance (#399)

    public async Task<MetaverseObjectProvenance?> GetMetaverseObjectProvenanceAsync(Guid metaverseObjectId)
    {
        var exists = await Repository.Database.MetaverseObjects.AsNoTracking().AnyAsync(mo => mo.Id == metaverseObjectId);
        if (!exists)
            return null;

        var result = new MetaverseObjectProvenance { MetaverseObjectId = metaverseObjectId };

        // Grouped in SQL: a multi-valued attribute can hold well over 100K values, so this must cost one
        // aggregate query, never a row per value.
        var groups = await Repository.Database.MetaverseObjectAttributeValues
            .AsNoTracking()
            .Where(av => av.MetaverseObject.Id == metaverseObjectId)
            .GroupBy(av => new
            {
                av.AttributeId,
                AttributeName = av.Attribute.Name,
                av.ContributedBySystemId,
                av.ContributedBySyncRuleId,
                av.ContributedByKind,
                av.ContributedByClaimType,
                av.NullValue
            })
            .Select(g => new
            {
                g.Key.AttributeId,
                g.Key.AttributeName,
                g.Key.ContributedBySystemId,
                g.Key.ContributedBySyncRuleId,
                g.Key.ContributedByKind,
                g.Key.ContributedByClaimType,
                g.Key.NullValue,
                Count = g.Count()
            })
            .ToListAsync();

        if (groups.Count == 0)
            return result;

        // Resolve contributing system/rule names in one lookup each, rather than per group.
        var systemIds = groups.Where(g => g.ContributedBySystemId.HasValue).Select(g => g.ContributedBySystemId!.Value).Distinct().ToList();
        var ruleIds = groups.Where(g => g.ContributedBySyncRuleId.HasValue).Select(g => g.ContributedBySyncRuleId!.Value).Distinct().ToList();

        var systemNames = systemIds.Count == 0
            ? new Dictionary<int, string>()
            : await Repository.Database.ConnectedSystems.AsNoTracking()
                .Where(cs => systemIds.Contains(cs.Id))
                .Select(cs => new { cs.Id, cs.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name);

        var ruleNames = ruleIds.Count == 0
            ? new Dictionary<int, string>()
            : await Repository.Database.SyncRules.AsNoTracking()
                .Where(r => ruleIds.Contains(r.Id))
                .Select(r => new { r.Id, r.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name);

        foreach (var attributeGroup in groups.GroupBy(g => new { g.AttributeId, g.AttributeName }))
        {
            var origins = attributeGroup
                .Select(g => new
                {
                    Origin = ProvenanceLogic.ResolveOrigin(
                        g.ContributedBySystemId,
                        g.ContributedBySyncRuleId,
                        g.NullValue,
                        g.ContributedBySystemId.HasValue ? systemNames.GetValueOrDefault(g.ContributedBySystemId.Value) : null,
                        g.ContributedBySyncRuleId.HasValue ? ruleNames.GetValueOrDefault(g.ContributedBySyncRuleId.Value) : null,
                        g.ContributedByKind,
                        g.ContributedByClaimType),
                    g.Count
                })
                .OrderByDescending(x => x.Count)
                .Select(x => x.Origin)
                .ToList();

            result.Attributes.Add(new MetaverseAttributeOriginSummary
            {
                AttributeId = attributeGroup.Key.AttributeId,
                AttributeName = attributeGroup.Key.AttributeName,
                Origins = origins
            });
        }

        return result;
    }

    public async Task<int?> GetMetaverseObjectTypeIdAsync(Guid metaverseObjectId)
    {
        return await Repository.Database.MetaverseObjects
            .AsNoTracking()
            .Where(mo => mo.Id == metaverseObjectId)
            .Select(mo => (int?)mo.Type.Id)
            .SingleOrDefaultAsync();
    }

    public async Task<(List<ProvenanceValue> Values, int TotalCount)> GetMetaverseAttributeCurrentValuesAsync(
        Guid metaverseObjectId, int attributeId, int cap)
    {
        var baseQuery = Repository.Database.MetaverseObjectAttributeValues
            .AsNoTracking()
            .Where(av => av.MetaverseObject.Id == metaverseObjectId && av.AttributeId == attributeId);

        var totalCount = await baseQuery.CountAsync();
        if (totalCount == 0)
            return (new List<ProvenanceValue>(), 0);

        var rows = await Repository.Database.MetaverseObjectValuesOf(metaverseObjectId)
            .AsNoTracking()
            .Where(av => av.AttributeId == attributeId)
            .OrderBy(av => av.Id)
            .Take(cap)
            .Select(av => new
            {
                av.Id,
                av.StringValue,
                av.IntValue,
                av.LongValue,
                av.DecimalValue,
                av.DateTimeValue,
                av.GuidValue,
                av.BoolValue,
                ByteLength = av.ByteValue != null ? av.ByteValue.Length : (int?)null,
                av.ContributedBySystemId,
                ContributedBySystemName = av.ContributedBySystem != null ? av.ContributedBySystem.Name : null,
                av.ContributedBySyncRuleId,
                ContributedBySyncRuleName = av.ContributedBySyncRule != null ? av.ContributedBySyncRule.Name : null,
                av.ContributedByKind,
                av.ContributedByClaimType,
                av.NullValue,
                av.ReferenceValueId,
                ReferenceTypeName = av.ReferenceValue != null ? av.ReferenceValue.Type.Name : null,
                ReferenceTypePluralName = av.ReferenceValue != null ? av.ReferenceValue.Type.PluralName : null,
                ReferenceDisplayName = av.ReferenceValue != null ? av.ReferenceValue.CachedDisplayName : null
            })
            .ToListAsync();

        var values = rows.Select(r => new ProvenanceValue
        {
            Id = r.Id,
            DisplayValue = FormatTypedValueForDisplay(
                r.StringValue, r.IntValue, r.LongValue, r.DecimalValue, r.DateTimeValue, r.GuidValue, r.BoolValue,
                r.ByteLength, r.ReferenceDisplayName, r.ReferenceValueId),
            ReferenceMetaverseObjectId = r.ReferenceValueId,
            ReferenceTypeName = r.ReferenceTypeName,
            ReferenceTypePluralName = r.ReferenceTypePluralName,
            Origin = ProvenanceLogic.ResolveOrigin(r.ContributedBySystemId, r.ContributedBySyncRuleId, r.NullValue, r.ContributedBySystemName,
                r.ContributedBySyncRuleName, r.ContributedByKind, r.ContributedByClaimType)
        }).ToList();

        return (values, totalCount);
    }

    public async Task<ProvenanceConnectedSystemObject?> GetContributingConnectedSystemObjectAsync(
        Guid metaverseObjectId, int connectedSystemId, int? contributingSyncRuleId)
    {
        int? preferredTypeId = null;
        if (contributingSyncRuleId.HasValue)
        {
            var ruleId = contributingSyncRuleId.Value;
            preferredTypeId = await Repository.Database.SyncRules
                .AsNoTracking()
                .Where(r => r.Id == ruleId)
                .Select(r => (int?)r.ConnectedSystemObjectTypeId)
                .SingleOrDefaultAsync();
        }

        var connectedSystemNameAttributesLower = ObjectNaming.ConnectedSystemNameAttributes
            .Select(name => name.ToLower())
            .ToList();

        var candidates = await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .AsSplitQuery()
            .Where(cso => cso.MetaverseObjectId == metaverseObjectId && cso.ConnectedSystemId == connectedSystemId)
            .Include(cso => cso.ConnectedSystem)
            .Include(cso => cso.Type)
            .Include(cso => cso.AttributeValues.Where(av =>
                connectedSystemNameAttributesLower.Contains(av.Attribute.Name.ToLower()) ||
                av.Attribute.IsExternalId ||
                av.Attribute.IsSecondaryExternalId))
                .ThenInclude(av => av.Attribute)
            .ToListAsync();

        if (candidates.Count == 0)
            return null;

        var chosen = candidates.FirstOrDefault(c => c.TypeId == preferredTypeId) ?? candidates[0];

        return new ProvenanceConnectedSystemObject
        {
            Id = chosen.Id,
            ConnectedSystemId = chosen.ConnectedSystemId,
            ConnectedSystemName = chosen.ConnectedSystem.Name,
            TypeName = chosen.Type.Name,
            DisplayName = chosen.NameOrId,
            ExternalId = chosen.ExternalIdAttributeValue?.ToStringNoName()
        };
    }

    public async Task<ConnectedSystemObject?> GetJoinedConnectedSystemObjectForProvenanceAsync(
        Guid metaverseObjectId, int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .AsSplitQuery()
            .Include(cso => cso.Type)
                .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.ReferenceValue)
            .FirstOrDefaultAsync(cso =>
                cso.MetaverseObjectId == metaverseObjectId &&
                cso.ConnectedSystemId == connectedSystemId &&
                cso.TypeId == connectedSystemObjectTypeId);
    }

    public async Task<ProvenanceChange?> GetLastAttributeSetChangeAsync(Guid metaverseObjectId, int attributeId)
    {
        var change = await Repository.Database.MetaverseObjectChangeAttributeValues
            .AsNoTracking()
            .Where(vc =>
                vc.ValueChangeType == ValueChangeType.Add &&
                EF.Property<int?>(vc.MetaverseObjectChangeAttribute, "AttributeId") == attributeId &&
                vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.MetaverseObjectId == metaverseObjectId)
            .OrderByDescending(vc => vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ChangeTime)
            .Select(vc => new ProvenanceChange
            {
                ChangeTime = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ChangeTime,
                // A change made outside synchronisation, such as a removal by hand (#3059), has an Activity of its own and no item.
                ActivityId = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem != null
                    ? vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem.Activity!.Id
                    : vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityId,
                ActivityRunProfileExecutionItemId = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItemId,
                ActivityDescription = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem != null
                    ? vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem.Activity!.TargetName
                    : null,
                InitiatedByName = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.InitiatedByName,
                ChangeInitiatorType = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ChangeInitiatorType
            })
            .FirstOrDefaultAsync();

        if (change != null && change.ActivityDescription == null)
            change.ActivityDescription = DescribeNonSyncChange(change.ChangeInitiatorType);

        return change;
    }

    public async Task<List<GeneratedValueOwnership>> GetGeneratedValueOwnershipsAsync(Guid metaverseObjectId)
    {
        return await Repository.Database.GeneratedValueAssignments
            .AsNoTracking()
            .Where(a => a.MetaverseObjectId == metaverseObjectId && a.MetaverseAttributeId != null)
            .Select(a => new GeneratedValueOwnership
            {
                AttributeId = a.MetaverseAttributeId!.Value,
                SyncRuleId = a.SyncRuleMappingGeneration!.SyncRuleMapping!.SyncRuleId,
                SyncRuleMappingId = a.SyncRuleMappingGeneration.SyncRuleMappingId,
                Value = a.Value,
                PreviousValue = a.PreviousValue,
                Corrected = a.RemediationCount > 0,
                // The object holds the assignment's value from the generating rule. A generated value targets a
                // Text or Number attribute, so the value is compared as text against whichever column holds it.
                IsCurrentValue = Repository.Database.MetaverseObjectAttributeValues.Any(av =>
                    av.MetaverseObject.Id == metaverseObjectId &&
                    av.AttributeId == a.MetaverseAttributeId &&
                    av.ContributedBySyncRuleId == a.SyncRuleMappingGeneration.SyncRuleMapping.SyncRuleId &&
                    (av.StringValue == a.Value ||
                     (av.IntValue != null && av.IntValue.ToString() == a.Value) ||
                     (av.LongValue != null && av.LongValue.ToString() == a.Value)))
            })
            .ToListAsync();
    }

    public async Task<List<MetaverseAttributeHistoryRawEntry>> GetAttributeHistoryRawEntriesAsync(
        Guid metaverseObjectId, int attributeId, int rawCap)
    {
        var rows = await Repository.Database.MetaverseObjectChangeAttributeValues
            .AsNoTracking()
            .Where(vc =>
                EF.Property<int?>(vc.MetaverseObjectChangeAttribute, "AttributeId") == attributeId &&
                vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.MetaverseObjectId == metaverseObjectId)
            .OrderByDescending(vc => vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ChangeTime)
            .ThenByDescending(vc => vc.Id)
            .Take(rawCap)
            .Select(vc => new
            {
                ChangeId = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.Id,
                vc.ValueChangeType,
                vc.StringValue,
                vc.IntValue,
                vc.LongValue,
                vc.DecimalValue,
                vc.DateTimeValue,
                vc.GuidValue,
                vc.BoolValue,
                vc.ByteValueLength,
                vc.ReferenceValueId,
                // By the id the value holds, which is kept after the referenced object goes (#2669).
                ReferenceDisplayName = Repository.Database.MetaverseObjects
                    .Where(referenced => referenced.Id == vc.ReferenceValueId)
                    .Select(referenced => referenced.CachedDisplayName)
                    .FirstOrDefault(),
                vc.ContributedBySyncRuleId,
                vc.ContributedBySyncRuleName,
                vc.ContributedByKind,
                vc.ContributedByClaimType,
                ChangeTime = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ChangeTime,
                // A change made outside synchronisation, such as a removal by hand (#3059), has an Activity of its own and no item.
                ActivityId = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem != null
                    ? vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem.Activity!.Id
                    : vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityId,
                ActivityRunProfileExecutionItemId = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItemId,
                ActivityDescription = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem != null
                    ? vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ActivityRunProfileExecutionItem.Activity!.TargetName
                    : null,
                InitiatedByName = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.InitiatedByName,
                ChangeInitiatorType = vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.ChangeInitiatorType
            })
            .ToListAsync();

        return rows.Select(r => new MetaverseAttributeHistoryRawEntry
        {
            ChangeId = r.ChangeId,
            ValueChangeType = r.ValueChangeType,
            DisplayValue = FormatTypedValueForDisplay(
                r.StringValue, r.IntValue, r.LongValue, r.DecimalValue, r.DateTimeValue, r.GuidValue, r.BoolValue,
                r.ByteValueLength, r.ReferenceDisplayName, r.ReferenceValueId),
            SyncRuleId = r.ContributedBySyncRuleId,
            SyncRuleName = r.ContributedBySyncRuleName,
            ContributedByKind = r.ContributedByKind,
            ClaimType = r.ContributedByClaimType,
            Change = new ProvenanceChange
            {
                ChangeTime = r.ChangeTime,
                ActivityId = r.ActivityId,
                ActivityRunProfileExecutionItemId = r.ActivityRunProfileExecutionItemId,
                ActivityDescription = r.ActivityDescription ?? DescribeNonSyncChange(r.ChangeInitiatorType),
                InitiatedByName = r.InitiatedByName,
                ChangeInitiatorType = r.ChangeInitiatorType
            }
        }).ToList();
    }

    /// <summary>
    /// Formats a raw typed value column set as display text (#399), shared between current-value and
    /// change-history provenance projections. Mirrors <see cref="MetaverseObjectAttributeValue.ToString()"/>'s
    /// value selection, minus the attribute name prefix, plus resolving a reference to its display name.
    /// </summary>
    private static string? FormatTypedValueForDisplay(
        string? stringValue, int? intValue, long? longValue, decimal? decimalValue, DateTime? dateTimeValue,
        Guid? guidValue, bool? boolValue, int? byteLength, string? referenceDisplayName, Guid? referenceId)
    {
        if (!string.IsNullOrEmpty(stringValue))
            return stringValue;

        if (intValue.HasValue)
            return intValue.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (longValue.HasValue)
            return longValue.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (decimalValue.HasValue)
            return decimalValue.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (dateTimeValue.HasValue)
            return DateTimeAttributeValue.ToDisplayString(dateTimeValue.Value);

        if (guidValue.HasValue)
            return guidValue.Value.ToString();

        if (boolValue.HasValue)
            return boolValue.Value.ToString();

        if (byteLength.HasValue)
            return $"{byteLength.Value} bytes";

        if (referenceId.HasValue)
            return referenceDisplayName ?? referenceId.Value.ToString();

        return null;
    }

    /// <summary>A sensible Activity description for a change with no Run Profile execution item (#399).</summary>
    private static string DescribeNonSyncChange(MetaverseObjectChangeInitiatorType initiatorType) => initiatorType switch
    {
        MetaverseObjectChangeInitiatorType.User => "Direct edit",
        MetaverseObjectChangeInitiatorType.WorkflowInstance => "Workflow",
        MetaverseObjectChangeInitiatorType.GroupMembershipRuleEvaluation => "Group Membership Rule evaluation",
        MetaverseObjectChangeInitiatorType.SynchronisationRule => "Synchronisation",
        MetaverseObjectChangeInitiatorType.ExampleData => "Example data",
        MetaverseObjectChangeInitiatorType.System => "System-initiated change",
        _ => "Change"
    };

    #endregion

    /// <summary>
    /// Updates a Metaverse Object and the attribute values it owns.
    /// </summary>
    /// <remarks>
    /// <c>Update</c> attaches explicitly, so unlike a load-mutate-save path this is unaffected by the context's query
    /// tracking behaviour. It does traverse the graph, though, and a Metaverse Object reaches Roles through a
    /// many-to-many skip navigation whose join rows EF cannot tell from new ones; passing a detached object with Roles
    /// loaded would try to re-insert them and fail on the join table's primary key. No caller does: the sign-in path
    /// loads the object tracked and without Roles. Keep it that way, or narrow this to the object's own columns.
    /// </remarks>
    public async Task UpdateMetaverseObjectAsync(MetaverseObject metaverseObject)
    {
        Repository.Database.Update(metaverseObject);
        AddCarriedChangeRecords(metaverseObject, newOnly: true);
        await Repository.Database.SaveChangesAsync();
    }

    /// <inheritdoc />
    /// <remarks>
    /// The object's columns are written by a statement guarded by the row version it was read with, not by an EF save of
    /// the object: the object comes from another context (the portal loads in one scope and saves in another), and an
    /// <c>Update</c> would walk its graph. A synchronisation that changed the object since it was read makes the guard
    /// match nothing, and the whole removal is undone with a <see cref="DbUpdateConcurrencyException"/>.
    /// </remarks>
    public async Task RemoveMetaverseObjectAttributeValuesAsync(MetaverseObject metaverseObject, IReadOnlyCollection<Guid> valueIds)
    {
        ArgumentNullException.ThrowIfNull(metaverseObject);
        ArgumentNullException.ThrowIfNull(valueIds);

        await using var ownTransaction = Repository.Database.Database.CurrentTransaction == null
            ? await Repository.Database.Database.BeginTransactionAsync()
            : null;

        var metaverseObjectId = metaverseObject.Id;
        var ids = valueIds.ToList();
        var deleted = await Repository.Database.MetaverseObjectAttributeValues
            .Where(av => EF.Property<Guid>(av, "MetaverseObjectId") == metaverseObjectId && ids.Contains(av.Id))
            .ExecuteDeleteAsync();
        if (deleted != ids.Count)
        {
            throw new DbUpdateConcurrencyException(
                $"Metaverse Object {metaverseObjectId} no longer holds {ids.Count - deleted} of the {ids.Count} value(s) to remove; it changed since it was read.");
        }

        var rowVersion = metaverseObject.xmin;
        var updated = await Repository.Database.MetaverseObjects
            .Where(m => m.Id == metaverseObjectId && m.xmin == rowVersion)
            .ExecuteUpdateAsync(set => set
                .SetProperty(m => m.ScopeReviewPending, metaverseObject.ScopeReviewPending)
                .SetProperty(m => m.UnsynchronisedChangesJson, metaverseObject.UnsynchronisedChangesJson)
                .SetProperty(m => m.CachedDisplayName, metaverseObject.CachedDisplayName)
                .SetProperty(m => m.LastUpdated, metaverseObject.LastUpdated));
        if (updated != 1)
            throw new DbUpdateConcurrencyException($"Metaverse Object {metaverseObjectId} changed since it was read.");

        AddCarriedChangeRecords(metaverseObject, newOnly: true);
        await Repository.Database.SaveChangesAsync();

        if (ownTransaction != null)
            await ownTransaction.CommitAsync();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A contributor is an enabled import rule that flows into the attribute, whose Connected System has a non-obsolete
    /// object of the rule's type joined to the Metaverse Object. A value is "no longer supplied" when its recorded rule
    /// is not such a contributor for its object (deleted, disabled, no longer flowing into the attribute, or its
    /// system's object gone). Values set outside synchronisation (a sign-in claim, JIM itself, a person) are left out:
    /// no contribution mode affects them. Raw SQL, since the read is one statement over three large tables.
    /// </remarks>
    public async Task<ContributionModeImpactCounts> GetContributionModeImpactCountsAsync(int attributeId)
    {
        var connection = Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = connection.CreateCommand();
        command.CommandText =
            @"WITH contributors AS (
                  SELECT DISTINCT c.""MetaverseObjectId"" AS mvo_id, r.""Id"" AS rule_id
                  FROM ""SyncRules"" r
                  JOIN ""SyncRuleMappings"" m ON m.""SyncRuleId"" = r.""Id"" AND m.""TargetMetaverseAttributeId"" = @attributeId
                  JOIN ""ConnectedSystemObjects"" c ON c.""ConnectedSystemId"" = r.""ConnectedSystemId"" AND c.""TypeId"" = r.""ConnectedSystemObjectTypeId""
                  JOIN ""MetaverseObjects"" mo ON mo.""Id"" = c.""MetaverseObjectId"" AND mo.""TypeId"" = r.""MetaverseObjectTypeId""
                  WHERE r.""Direction"" = @import AND r.""Enabled"" AND c.""Status"" <> @obsolete
              ),
              vals AS (
                  SELECT v.""MetaverseObjectId"" AS mvo_id, v.""ContributedBySyncRuleId"" AS rule_id,
                         NOT EXISTS (SELECT 1 FROM contributors k
                                     WHERE k.mvo_id = v.""MetaverseObjectId"" AND k.rule_id = v.""ContributedBySyncRuleId"") AS stale
                  FROM ""MetaverseObjectAttributeValues"" v
                  WHERE v.""AttributeId"" = @attributeId AND NOT v.""NullValue""
                    AND (v.""ContributedByKind"" IS NULL OR v.""ContributedByKind"" = @syncRuleKind)
              ),
              per_object AS (
                  SELECT mvo_id,
                         COUNT(*) FILTER (WHERE stale) AS stale_values,
                         COUNT(DISTINCT rule_id) FILTER (WHERE NOT stale) AS live_rules
                  FROM vals GROUP BY mvo_id
              ),
              joined AS (SELECT mvo_id, COUNT(*) AS joined_rules FROM contributors GROUP BY mvo_id)
              SELECT
                  COALESCE((SELECT SUM(stale_values) FROM per_object), 0)::int,
                  (SELECT COUNT(*) FROM per_object WHERE stale_values > 0)::int,
                  (SELECT COUNT(*) FROM per_object WHERE live_rules >= 2)::int,
                  (SELECT COUNT(*) FROM per_object WHERE stale_values > 0 OR live_rules >= 2)::int,
                  (SELECT COUNT(*) FROM joined j LEFT JOIN per_object p ON p.mvo_id = j.mvo_id
                   WHERE j.joined_rules >= 2 AND COALESCE(p.live_rules, 0) < j.joined_rules)::int";
        AddParameter("attributeId", attributeId);
        AddParameter("import", (int)SyncRuleDirection.Import);
        AddParameter("obsolete", (int)ConnectedSystemObjectStatus.Obsolete);
        AddParameter("syncRuleKind", (int)ValueContributorKind.SynchronisationRule);

        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new ContributionModeImpactCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));

        void AddParameter(string name, int value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>
    /// Marks the change records the portal carries on <see cref="MetaverseObject.Changes"/> for insertion, naming the
    /// object by its id. The carrier is not a relationship (#2669), so neither <c>Update</c> nor <c>Add</c> reaches the
    /// records; they are added here, each with its attribute changes and values.
    /// </summary>
    /// <param name="metaverseObject">The object whose carried records to add; its id is set by now.</param>
    /// <param name="newOnly">Add only records not yet saved (no id yet), so an object updated twice does not insert the
    /// first update's record again.</param>
    private void AddCarriedChangeRecords(MetaverseObject metaverseObject, bool newOnly)
    {
        foreach (var change in metaverseObject.Changes.Where(c => !newOnly || c.Id == Guid.Empty))
        {
            change.MetaverseObjectId = metaverseObject.Id;
            Repository.Database.Entry(change).State = EntityState.Added;
            foreach (var attributeChange in change.AttributeChanges)
            {
                // The attribute is named by plain id (#2931); the working reference is not a relationship.
                attributeChange.AttributeId = attributeChange.AttributeIdForWrite();
                Repository.Database.Entry(attributeChange).State = EntityState.Added;
                foreach (var valueChange in attributeChange.ValueChanges)
                    Repository.Database.Entry(valueChange).State = EntityState.Added;
            }
        }
    }

    public async Task CreateMetaverseObjectAsync(MetaverseObject metaverseObject)
    {
        // Attach existing entities referenced by nav properties so EF recognises them
        // as existing and doesn't attempt to insert them as new rows.
        if (metaverseObject.Type != null && Repository.Database.Entry(metaverseObject.Type).State == EntityState.Detached)
            Repository.Database.MetaverseObjectTypes.Attach(metaverseObject.Type);

        foreach (var av in metaverseObject.AttributeValues)
        {
            if (av.Attribute != null && Repository.Database.Entry(av.Attribute).State == EntityState.Detached)
                Repository.Database.MetaverseAttributes.Attach(av.Attribute);
        }

        // Use Entry().State instead of Add() to avoid graph traversal that would
        // override the Unchanged state of attached entities (Type, Attributes) to Added.
        Repository.Database.Entry(metaverseObject).State = EntityState.Added;
        foreach (var av in metaverseObject.AttributeValues)
            Repository.Database.Entry(av).State = EntityState.Added;

        // The change history records persist alongside the MVO, naming it by the id it was given just above.
        AddCarriedChangeRecords(metaverseObject, newOnly: false);

        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Creates multiple Metaverse Objects in a single batch operation.
    /// This is more efficient than calling CreateMetaverseObjectAsync for each object.
    /// </summary>
    /// <param name="metaverseObjects">The list of Metaverse Objects to create.</param>
    public async Task CreateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
    {
        var objectList = metaverseObjects.ToList();
        if (objectList.Count == 0)
            return;

        Repository.Database.MetaverseObjects.AddRange(objectList);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Updates multiple Metaverse Objects in a single batch operation.
    /// This is more efficient than calling UpdateMetaverseObjectAsync for each object.
    /// </summary>
    /// <param name="metaverseObjects">The list of Metaverse Objects to update.</param>
    public async Task UpdateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
    {
        var objectList = metaverseObjects.ToList();
        if (objectList.Count == 0)
            return;

        // Always use explicit per-entity state management for MVOs and their attribute values.
        // This avoids three problems:
        // 1. When entities are detached (after ClearChangeTracker), UpdateRange traverses the
        //    full object graph and hits identity conflicts on shared MetaverseAttribute entities.
        // 2. When AutoDetectChangesEnabled is disabled (during cross-page reference resolution),
        //    UpdateRange marks the MVO as Modified but does NOT detect newly added attribute
        //    values in the collection, causing them to silently not be persisted.
        // 3. When AutoDetectChangesEnabled is disabled, attribute values removed from the
        //    MVO.AttributeValues collection are not detected by SaveChangesAsync, causing
        //    stale values to remain in the database (e.g., single-valued attributes accumulating
        //    multiple values when replaced).
        //
        // By explicitly setting Entry().State on each attribute value, we ensure new attribute
        // values (IsKeySet=false → Added) are always persisted regardless of change detection.
        // By explicitly marking removed attribute values as Deleted, we ensure they are cleaned up.
        foreach (var mvo in objectList)
        {
            Repository.UpdateDetachedSafe(mvo);

            // Detect attribute values that were removed from the collection but are still tracked.
            // When AutoDetectChangesEnabled is disabled, EF does not scan collections for removals
            // during SaveChangesAsync, so removed values silently persist in the database.
            var currentAvIds = new HashSet<Guid>(mvo.AttributeValues.Where(av => av.Id != Guid.Empty).Select(av => av.Id));
            var trackedAvEntries = Repository.Database.ChangeTracker.Entries<MetaverseObjectAttributeValue>()
                .Where(e => e.Entity.MetaverseObject == mvo &&
                            e.Entity.Id != Guid.Empty &&
                            e.State is not EntityState.Deleted and not EntityState.Detached &&
                            !currentAvIds.Contains(e.Entity.Id))
                .ToList();

            foreach (var removedEntry in trackedAvEntries)
                removedEntry.State = EntityState.Deleted;

            foreach (var av in mvo.AttributeValues)
            {
                var avEntry = Repository.Database.Entry(av);
                if (avEntry.State is EntityState.Detached or EntityState.Unchanged)
                    avEntry.State = avEntry.IsKeySet ? EntityState.Modified : EntityState.Added;
            }
        }

        await Repository.Database.SaveChangesAsync();
    }

    public async Task<MetaverseObject?> GetMetaverseObjectByTypeAndAttributeAsync(MetaverseObjectType metaverseObjectType, MetaverseAttribute metaverseAttribute, string attributeValue)
    {
        return await GetOnlyHolderAsync(metaverseAttribute, Repository.Database.MetaverseObjectAttributeValues
            .Where(av =>
                av.Attribute.Id == metaverseAttribute.Id &&
                av.StringValue != null && av.StringValue == attributeValue &&
                av.MetaverseObject.Type.Id == metaverseObjectType.Id));
    }

    public async Task<MetaverseObject?> GetMetaverseObjectByTypeAndAttributeAsync(MetaverseObjectType metaverseObjectType, MetaverseAttribute metaverseAttribute, Guid attributeValue)
    {
        return await GetOnlyHolderAsync(metaverseAttribute, Repository.Database.MetaverseObjectAttributeValues
            .Where(av =>
                av.Attribute.Id == metaverseAttribute.Id &&
                av.GuidValue == attributeValue &&
                av.MetaverseObject.Type.Id == metaverseObjectType.Id));
    }

    /// <summary>
    /// The one Metaverse Object holding a matching attribute value, with its attribute values, or null when none does.
    /// </summary>
    /// <exception cref="MetaverseObjectNotUniqueException">More than one holds it (#3447).</exception>
    private static async Task<MetaverseObject?> GetOnlyHolderAsync(MetaverseAttribute metaverseAttribute, IQueryable<MetaverseObjectAttributeValue> matches)
    {
        try
        {
            // AsTracking required: the Include path MetaverseObjectAttributeValue -> MetaverseObject -> AttributeValues
            // creates a cycle that EF Core forbids in no-tracking queries (no identity resolution to break the cycle).
            var match = await matches
                .AsTracking()
                .Include(q => q.MetaverseObject)
                .ThenInclude(mo => mo.AttributeValues)
                .ThenInclude(av => av.Attribute)
                .SingleOrDefaultAsync();

            return match?.MetaverseObject;
        }
        catch (InvalidOperationException ex)
        {
            // SingleOrDefault throws this for a second match, among other things, so look before saying so.
            var holders = await matches.Select(av => av.MetaverseObject.Id).Distinct().OrderBy(id => id).ToListAsync();
            if (holders.Count > 1)
                throw new MetaverseObjectNotUniqueException(metaverseAttribute.Name, holders, ex);
            throw;
        }
    }

    public async Task<int> GetMetaverseObjectCountAsync()
    {
        return await Repository.Database.MetaverseObjects.CountAsync();
    }

    public async Task<int> GetMetaverseObjectOfTypeCountAsync(int metaverseObjectTypeId)
    {
        return await Repository.Database.MetaverseObjects.Where(x => x.Type.Id == metaverseObjectTypeId).CountAsync();
    }

    public async Task<Dictionary<int, int>> GetExportReviewPendingCountsAsync(IReadOnlyCollection<int> metaverseObjectTypeIds)
    {
        ArgumentNullException.ThrowIfNull(metaverseObjectTypeIds);
        if (metaverseObjectTypeIds.Count == 0)
            return [];

        // The flag is rare and its partial index (IX_MetaverseObjects_ScopeReviewPending) holds only the flagged rows, so
        // the planner starts from that index and groups what it finds; the type filter is applied to those few rows.
        var typeIds = metaverseObjectTypeIds.ToArray();
        return await Repository.Database.MetaverseObjects
            .Where(mvo => mvo.ScopeReviewPending && typeIds.Contains(mvo.Type.Id))
            .GroupBy(mvo => mvo.Type.Id)
            .Select(group => new { TypeId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.TypeId, row => row.Count);
    }

    /// <summary>
    /// Recursively builds a parenthesised SQL boolean expression for a predefined-search criteria group:
    /// its criteria and nested child groups combined with AND (group type All) or OR (group type Any).
    /// An empty group (no criteria and no child groups) is always-true and renders as <c>TRUE</c>, matching
    /// the in-memory semantics of <see cref="JIM.Application"/>'s scoping evaluator. The shared
    /// <paramref name="criteriaIndex"/> is incremented per criterion so parameter names stay unique across the tree.
    /// </summary>
    private static string BuildPredefinedSearchGroupSql(PredefinedSearchCriteriaGroup group, ref int criteriaIndex, List<NpgsqlParameter> parameters, DateTime nowUtc)
    {
        var clauses = new List<string>();

        foreach (var criteria in group.Criteria)
        {
            clauses.Add(BuildPredefinedSearchCriterionSql(criteria, criteriaIndex, parameters, nowUtc));
            criteriaIndex++;
        }

        foreach (var childGroup in group.ChildGroups)
            clauses.Add(BuildPredefinedSearchGroupSql(childGroup, ref criteriaIndex, parameters, nowUtc));

        // An empty group matches everything (parity with ScopingEvaluationServer's empty-group handling).
        if (clauses.Count == 0)
            return "TRUE";

        var joiner = group.Type == SearchGroupType.All ? " AND " : " OR ";
        return $"({string.Join(joiner, clauses)})";
    }

    /// <summary>
    /// The attribute value column a list sorted by an attribute of this data type orders on. Each type is stored in its own
    /// column, so ordering every type on the text one left dates, numbers and Booleans in no order at all.
    /// </summary>
    private static string SortColumnFor(AttributeDataType? dataType) => dataType switch
    {
        AttributeDataType.Number => "IntValue",
        AttributeDataType.LongNumber => "LongValue",
        AttributeDataType.Decimal => "DecimalValue",
        AttributeDataType.DateTime => "DateTimeValue",
        AttributeDataType.Boolean => "BoolValue",
        AttributeDataType.Guid => "GuidValue",
        _ => "StringValue"
    };

    /// <summary>
    /// Builds a parameterised EXISTS-based SQL fragment for a single predefined-search criterion.
    /// The attribute-value column is selected to match the attribute's data type (Text, Number, LongNumber,
    /// Decimal, DateTime, Boolean, Guid) so the per-column indexes on MetaverseObjectAttributeValues stay usable, and
    /// the requested comparison operator is validated against that data type. Adds the attribute-id and value
    /// parameters to <paramref name="parameters"/> (no value parameter for "has a value" and "has no value"). Throws <see cref="NotSupportedException"/> for an operator
    /// that does not apply to the attribute's data type (callers validate at the API boundary before reaching here).
    /// A criterion on a date of the Metaverse Object itself compares the object's own column instead
    /// (see <see cref="BuildObjectDateCriterionSql"/>).
    /// </summary>
    private static string BuildPredefinedSearchCriterionSql(PredefinedSearchCriteria criteria, int index, List<NpgsqlParameter> parameters, DateTime nowUtc)
    {
        if (criteria.ObjectProperty is { } objectProperty)
            return BuildObjectDateCriterionSql(criteria, objectProperty, index, parameters, nowUtc);

        var attrParam = $"@criteriaAttrId{index}";
        var valParamName = $"criteriaVal{index}";
        var valParam = $"@{valParamName}";
        parameters.Add(new NpgsqlParameter($"criteriaAttrId{index}", criteria.MetaverseAttributeId));

        var dataType = criteria.GetAttributeDataType()
            ?? throw new NotSupportedException("Predefined search criterion has no resolvable attribute data type.");

        // Operators mean exactly what they mean in Synchronisation Rule scoping (ScopingEvaluationServer, #1923, #1962):
        // a positive operator is met when ANY of the object's values satisfies it; a negated operator is given the
        // predicate of the operator it negates and is met when the object holds at least one value (asserted-null
        // markers excluded, #91) and NO value satisfies that predicate. An object with no value meets neither.
        string Exists(string predicate) =>
            $"""EXISTS (SELECT 1 FROM "MetaverseObjectAttributeValues" cav WHERE cav."MetaverseObjectId" = m."Id" AND cav."AttributeId" = {attrParam} AND {predicate})""";
        string NoValueMatches(string matchPredicate) =>
            $"""({Exists("NOT cav.\"NullValue\"")} AND NOT {Exists(matchPredicate)})""";

        NotSupportedException Unsupported() =>
            new($"SearchComparisonType.{criteria.ComparisonType} is not supported for {dataType} attributes.");

        // The presence operators (#2053) take no value and mean the same for every type: whether the object holds a
        // value at all, asserted-null markers excluded, exactly as the scoping evaluator counts values.
        const string heldValue = "NOT cav.\"NullValue\"";
        switch (criteria.ComparisonType)
        {
            case SearchComparisonType.HasValue:
                return Exists(heldValue);
            case SearchComparisonType.HasNoValue:
                return $"NOT {Exists(heldValue)}";
        }

        switch (dataType)
        {
            case AttributeDataType.Text:
            {
                // LIKE and ILIKE are given the value with %, _ and \ escaped, so it means what it says (#2053); equality is
                // given it as it is. Pattern operators are never translated to SQL: the catalogue does not offer them in a
                // Predefined Search, and Unsupported() refuses them if one is persisted anyway.
                var isLike = criteria.ComparisonType is SearchComparisonType.StartsWith or SearchComparisonType.NotStartsWith or
                    SearchComparisonType.EndsWith or SearchComparisonType.NotEndsWith or
                    SearchComparisonType.Contains or SearchComparisonType.NotContains;
                var boundValue = isLike && criteria.StringValue != null ? LikePattern.Escape(criteria.StringValue) : criteria.StringValue;
                parameters.Add(new NpgsqlParameter(valParamName, NpgsqlDbType.Text) { Value = (object?)boundValue ?? DBNull.Value });
                const string col = "cav.\"StringValue\"";
                // ILIKE is case-insensitive; LIKE / = are case-sensitive. lower() keeps equality case-insensitive.
                var equalsPredicate = criteria.CaseSensitive
                    ? $"{col} = {valParam}"
                    : $"lower({col}) = lower({valParam})";
                var startsWithPredicate = criteria.CaseSensitive
                    ? $"{col} IS NOT NULL AND {col} LIKE {valParam} || '%'"
                    : $"{col} IS NOT NULL AND {col} ILIKE {valParam} || '%'";
                var endsWithPredicate = criteria.CaseSensitive
                    ? $"{col} IS NOT NULL AND {col} LIKE '%' || {valParam}"
                    : $"{col} IS NOT NULL AND {col} ILIKE '%' || {valParam}";
                var containsPredicate = criteria.CaseSensitive
                    ? $"{col} IS NOT NULL AND {col} LIKE '%' || {valParam} || '%'"
                    : $"{col} IS NOT NULL AND {col} ILIKE '%' || {valParam} || '%'";
                return criteria.ComparisonType switch
                {
                    SearchComparisonType.Equals => Exists(equalsPredicate),
                    SearchComparisonType.NotEquals => NoValueMatches(equalsPredicate),
                    SearchComparisonType.StartsWith => Exists(startsWithPredicate),
                    SearchComparisonType.NotStartsWith => NoValueMatches(startsWithPredicate),
                    SearchComparisonType.EndsWith => Exists(endsWithPredicate),
                    SearchComparisonType.NotEndsWith => NoValueMatches(endsWithPredicate),
                    SearchComparisonType.Contains => Exists(containsPredicate),
                    SearchComparisonType.NotContains => NoValueMatches(containsPredicate),
                    _ => throw Unsupported()
                };
            }
            case AttributeDataType.Number:
                parameters.Add(new NpgsqlParameter(valParamName, NpgsqlDbType.Integer) { Value = (object?)criteria.IntValue ?? DBNull.Value });
                return BuildOrderedComparisonSql(criteria.ComparisonType, "cav.\"IntValue\"", valParam, Exists, NoValueMatches, Unsupported);
            case AttributeDataType.LongNumber:
                parameters.Add(new NpgsqlParameter(valParamName, NpgsqlDbType.Bigint) { Value = (object?)criteria.LongValue ?? DBNull.Value });
                return BuildOrderedComparisonSql(criteria.ComparisonType, "cav.\"LongValue\"", valParam, Exists, NoValueMatches, Unsupported);
            case AttributeDataType.Decimal:
                // PostgreSQL numeric comparison is scale-insensitive (5.0 = 5.00 is true), matching .NET decimal equality.
                parameters.Add(new NpgsqlParameter(valParamName, NpgsqlDbType.Numeric) { Value = (object?)criteria.DecimalValue ?? DBNull.Value });
                return BuildOrderedComparisonSql(criteria.ComparisonType, "cav.\"DecimalValue\"", valParam, Exists, NoValueMatches, Unsupported);
            case AttributeDataType.DateTime:
                parameters.Add(DateBoundaryParameter(valParamName, criteria, nowUtc));
                return BuildOrderedComparisonSql(criteria.ComparisonType, "cav.\"DateTimeValue\"", valParam, Exists, NoValueMatches, Unsupported);
            case AttributeDataType.Boolean:
                parameters.Add(new NpgsqlParameter(valParamName, NpgsqlDbType.Boolean) { Value = (object?)criteria.BoolValue ?? DBNull.Value });
                return criteria.ComparisonType switch
                {
                    SearchComparisonType.Equals => Exists($"cav.\"BoolValue\" = {valParam}"),
                    SearchComparisonType.NotEquals => NoValueMatches($"cav.\"BoolValue\" = {valParam}"),
                    _ => throw Unsupported()
                };
            case AttributeDataType.Guid:
                parameters.Add(new NpgsqlParameter(valParamName, NpgsqlDbType.Uuid) { Value = (object?)criteria.GuidValue ?? DBNull.Value });
                return criteria.ComparisonType switch
                {
                    SearchComparisonType.Equals => Exists($"cav.\"GuidValue\" = {valParam}"),
                    SearchComparisonType.NotEquals => NoValueMatches($"cav.\"GuidValue\" = {valParam}"),
                    _ => throw Unsupported()
                };
            default:
                throw new NotSupportedException($"Predefined search criteria are not supported for {dataType} attributes.");
        }
    }

    /// <summary>
    /// Builds the SQL predicate for a criterion on a date of the Metaverse Object itself, which compares the object's own
    /// column: no attribute value table is involved, and "has no value" is a null column. An object that has never changed
    /// has a null LastUpdated, so no ordering comparison matches it. The column name comes from the enum, never from input.
    /// </summary>
    private static string BuildObjectDateCriterionSql(PredefinedSearchCriteria criteria, MetaverseObjectProperty property, int index, List<NpgsqlParameter> parameters, DateTime nowUtc)
    {
        var column = property switch
        {
            MetaverseObjectProperty.Created => "m.\"Created\"",
            MetaverseObjectProperty.LastUpdated => "m.\"LastUpdated\"",
            _ => throw new NotSupportedException($"Predefined search criteria are not supported for the object date {property}.")
        };

        var valParamName = $"criteriaVal{index}";
        var valParam = $"@{valParamName}";
        var comparison = criteria.ComparisonType switch
        {
            SearchComparisonType.HasValue => "IS NOT NULL",
            SearchComparisonType.HasNoValue => "IS NULL",
            SearchComparisonType.LessThan => $"< {valParam}",
            SearchComparisonType.LessThanOrEquals => $"<= {valParam}",
            SearchComparisonType.GreaterThan => $"> {valParam}",
            SearchComparisonType.GreaterThanOrEquals => $">= {valParam}",
            _ => throw new NotSupportedException($"SearchComparisonType.{criteria.ComparisonType} is not supported for the object date {property}.")
        };

        if (SearchComparisonOperators.TakesValue(criteria.ComparisonType))
            parameters.Add(DateBoundaryParameter(valParamName, criteria, nowUtc));

        return $"{column} {comparison}";
    }

    /// <summary>
    /// The instant a date criterion compares with. A relative criterion is resolved to a literal boundary before binding,
    /// so the SQL sees a constant and the date's index stays usable; an absolute one uses its stored value.
    /// </summary>
    private static NpgsqlParameter DateBoundaryParameter(string name, PredefinedSearchCriteria criteria, DateTime nowUtc)
    {
        var dateBoundary = criteria.ValueMode == DateCriteriaValueMode.Relative && criteria.RelativeCount.HasValue && criteria.RelativeUnit.HasValue && criteria.RelativeDirection.HasValue
            ? RelativeDateResolver.Resolve(criteria.RelativeCount.Value, criteria.RelativeUnit.Value, criteria.RelativeDirection.Value, nowUtc)
            : NormaliseToUtc(criteria.DateTimeValue);
        return new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = (object?)dateBoundary ?? DBNull.Value };
    }

    /// <summary>
    /// Builds the SQL predicate for an ordered (Number / LongNumber / Decimal / DateTime) comparison, supporting
    /// equality and the four ordering operators. <paramref name="exists"/> applies a positive operator's predicate and
    /// <paramref name="noValueMatches"/> a negated operator's (given the predicate of the operator it negates). Throws
    /// for any operator that does not apply.
    /// </summary>
    private static string BuildOrderedComparisonSql(SearchComparisonType comparisonType, string column, string valParam, Func<string, string> exists, Func<string, string> noValueMatches, Func<NotSupportedException> unsupported)
    {
        return comparisonType switch
        {
            SearchComparisonType.Equals => exists($"{column} = {valParam}"),
            SearchComparisonType.NotEquals => noValueMatches($"{column} = {valParam}"),
            SearchComparisonType.LessThan => exists($"{column} < {valParam}"),
            SearchComparisonType.LessThanOrEquals => exists($"{column} <= {valParam}"),
            SearchComparisonType.GreaterThan => exists($"{column} > {valParam}"),
            SearchComparisonType.GreaterThanOrEquals => exists($"{column} >= {valParam}"),
            _ => throw unsupported()
        };
    }

    /// <summary>
    /// Ensures a DateTime is expressed as UTC before it is bound to a 'timestamp with time zone' parameter.
    /// Values stored by JIM are UTC (see DateTime handling in src/CLAUDE.md); Unspecified-kind values are treated as UTC.
    /// </summary>
    private static DateTime? NormaliseToUtc(DateTime? value)
    {
        if (!value.HasValue)
            return null;

        return value.Value.Kind switch
        {
            DateTimeKind.Utc => value.Value,
            DateTimeKind.Local => value.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
        };
    }

    /// <inheritdoc/>
    public async Task<PagedResultSet<MetaverseObjectHeader>> GetMetaverseObjectHeadersPagedAsync(
        PredefinedSearch predefinedSearch,
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        int? hasAttributeId = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (results, grossCount) = await QueryMetaverseObjectHeadersByRangeAsync(
            predefinedSearch, offset, pageSize, searchQuery, sortBy, sortDescending, hasAttributeId, includeTotalCount: true);

        var pagedResultSet = new PagedResultSet<MetaverseObjectHeader>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging derives TotalPages from it and
            // cannot work without it. Stated as an invariant rather than dereferenced, so the compiler and CodeQL
            // both see a non-nullable value.
            TotalResults = grossCount ?? throw new InvalidOperationException(
                "The paged header read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = results
        };

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let users try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;
    }

    /// <summary>
    /// The largest window <see cref="GetMetaverseObjectHeadersRangeAsync"/> will return, bounding the latency of a
    /// single read. It is deliberately five times the paged reader's page-size cap, because the two caps protect
    /// against different things: a page size is a number a person picked from a fixed list and never approaches 100,
    /// whereas a virtualiser asks for however many rows the viewport needs, and a cap it can actually reach truncates
    /// the window silently, rendering the shortfall as blank rows rather than raising anything.
    ///
    /// 500 puts it out of reach. The list grid is 100vh minus 320px at 36px per dense row, so the rows it needs are
    /// roughly (viewportHeight - 320) / 36, plus the virtualiser's overscan: about 51 on a 4K display, and about 474
    /// at Chrome's minimum 25% zoom on a 4320px-tall one, which is as far as CSS pixels stretch. If either the grid's
    /// height expression or its row height changes, redo that arithmetic rather than assuming this still holds.
    /// </summary>
    private const int MaxHeaderWindowSize = 500;

    /// <inheritdoc/>
    public async Task<RangeResultSet<MetaverseObjectHeader>> GetMetaverseObjectHeadersRangeAsync(
        PredefinedSearch predefinedSearch,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        int? hasAttributeId = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (results, grossCount) = await QueryMetaverseObjectHeadersByRangeAsync(
            predefinedSearch, offset, count, searchQuery, sortBy, sortDescending, hasAttributeId, includeTotalCount);

        return new RangeResultSet<MetaverseObjectHeader>
        {
            Results = results,
            TotalResults = grossCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range header reads: builds the projected, filtered and sorted header window for
    /// an absolute <paramref name="offset"/>/<paramref name="count"/> and returns it alongside the total match count,
    /// or null for that total when <paramref name="includeTotalCount"/> is false.
    /// Callers own input validation and clamping; this method assumes sane values.
    /// </summary>
    private async Task<(List<MetaverseObjectHeader> Results, int? TotalResults)> QueryMetaverseObjectHeadersByRangeAsync(
        PredefinedSearch predefinedSearch,
        int offset,
        int count,
        string? searchQuery,
        string? sortBy,
        bool sortDescending,
        int? hasAttributeId,
        bool includeTotalCount)
    {
        // Extract the attribute IDs to project from the PredefinedSearch
        var returnAttributeIds = predefinedSearch.Attributes
            .Select(a => a.MetaverseAttribute.Id)
            .ToList();

        // Use raw SQL for all queries — EF Core's query pipeline adds significant overhead
        // at 100k+ scale, while the underlying SQL executes in ~10-30ms.
        var connection = Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);

        var typeId = predefinedSearch.MetaverseObjectType.Id;

        // Build shared WHERE clause fragments and parameters for count + page queries
        var whereClause = """m."TypeId" = @typeId""";
        var sharedParams = new List<NpgsqlParameter> { new("typeId", typeId) };

        // Search filter — case-insensitive search across all string attribute values
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            whereClause += """
                 AND EXISTS (
                    SELECT 1 FROM "MetaverseObjectAttributeValues" sav
                    WHERE sav."MetaverseObjectId" = m."Id"
                      AND sav."StringValue" IS NOT NULL
                      AND sav."StringValue" ILIKE @searchPattern)
                """;
            sharedParams.Add(new NpgsqlParameter("searchPattern", LikePattern.Contains(searchQuery)));
        }

        // Attribute-presence filter (the hasAttribute: search token). Restricts results to objects of the type that
        // hold at least one value row for the attribute. Uses the same "any row for the attribute" predicate as
        // GetAttributeValueObjectCountsByTypeAsync, so the per-type "objects with a value" counts shown by the
        // attribute-deletion safeguards (#377) match this filtered list exactly. Asserted-null marker rows are
        // included deliberately: this is an admin-facing observability view, which surfaces positively-asserted
        // blanks just as the Metaverse Object views do (only the synchronisation hot path treats them as absent).
        if (hasAttributeId.HasValue)
        {
            whereClause += """
                 AND EXISTS (
                    SELECT 1 FROM "MetaverseObjectAttributeValues" hav
                    WHERE hav."MetaverseObjectId" = m."Id"
                      AND hav."AttributeId" = @hasAttributeId)
                """;
            sharedParams.Add(new NpgsqlParameter("hasAttributeId", hasAttributeId.Value));
        }

        // Criteria group filters.
        // Each criterion compares the typed attribute-value column that matches the attribute's data type
        // (so the per-column indexes on MetaverseObjectAttributeValues remain usable). Within a group, criteria
        // and nested child groups are combined with AND (group type All) or OR (group type Any); the top-level
        // groups are OR-ed together, matching the in-memory semantics of ScopingEvaluationServer. An empty group
        // is always-true. No criteria groups means no filter (all objects of the type).
        if (predefinedSearch.CriteriaGroups.Count > 0)
        {
            var criteriaIdx = 0;
            // Resolve "now" once for the whole query so every relative date criterion shares one boundary.
            var nowUtc = DateTime.UtcNow;
            var groupClauses = new List<string>();
            foreach (var group in predefinedSearch.CriteriaGroups)
                groupClauses.Add(BuildPredefinedSearchGroupSql(group, ref criteriaIdx, sharedParams, nowUtc));

            // Top-level groups are OR-ed. (A single seeded group reduces to just that group's clause.)
            whereClause += $" AND ({string.Join(" OR ", groupClauses)})";
        }

        // Count query - lean, no joins. It scans every matching object rather than a window of them, so it is the
        // expensive half of this method at scale and is skipped entirely when the caller already holds the total.
        // Sorting cannot change how many objects match, so a caller only has to re-count when the filters change.
        int? grossCount = null;
        if (includeTotalCount)
        {
            await using var countCmd = connection.CreateCommand();
            countCmd.CommandText = $"""SELECT COUNT(*)::int FROM "MetaverseObjects" m WHERE {whereClause}""";
            foreach (var p in sharedParams)
                countCmd.Parameters.Add(p.Clone());
            grossCount = (int)(await countCmd.ExecuteScalarAsync())!;
        }

        // Page ID query: get the IDs for the current page with sorting. The object's Id breaks ties (a shared department,
        // or everyone one import created), because PostgreSQL may order tied rows differently for each window, which would
        // repeat some objects and skip others.
        var createdOrderClause = sortDescending ? """m."Created" DESC""" : """m."Created" ASC""";
        string orderClause;
        NpgsqlParameter? sortParam = null;
        if (string.IsNullOrWhiteSpace(sortBy) || string.Equals(sortBy, MetaverseObjectHeader.CreatedSortKey, StringComparison.OrdinalIgnoreCase))
        {
            orderClause = createdOrderClause;
        }
        else if (string.Equals(sortBy, MetaverseObjectHeader.UpdatedSortKey, StringComparison.OrdinalIgnoreCase))
        {
            // An object that has never changed is the least recently updated, so it comes first oldest first and last newest
            // first, which is the opposite of where PostgreSQL puts a null.
            orderClause = sortDescending ? """m."LastUpdated" DESC NULLS LAST""" : """m."LastUpdated" ASC NULLS FIRST""";
        }
        else
        {
            // DisplayName sort uses the denormalised CachedDisplayName column directly,
            // avoiding the correlated subquery that causes ~300ms latency at 100k scale.
            if (string.Equals(sortBy, Constants.BuiltInAttributes.DisplayName, StringComparison.OrdinalIgnoreCase))
            {
                var direction = sortDescending ? "DESC" : "ASC";
                orderClause = $"""m."CachedDisplayName" {direction} NULLS LAST""";
            }
            else
            {
                // Other attributes: pre-resolve name to ID and data type, use correlated subquery
                var sortAttribute = predefinedSearch.Attributes
                    .FirstOrDefault(a => string.Equals(a.MetaverseAttribute.Name, sortBy, StringComparison.OrdinalIgnoreCase))
                    ?.MetaverseAttribute;
                var sortAttrId = sortAttribute?.Id;
                var sortAttrType = sortAttribute?.Type;

                if (sortAttrId == null)
                {
                    await using var lookupCmd = connection.CreateCommand();
                    // Attribute names ignore case (#2051); an exact name wins where two differ only in case.
                    lookupCmd.CommandText = """SELECT "Id", "Type" FROM "MetaverseAttributes" WHERE lower("Name") = lower(@name) ORDER BY ("Name" = @name) DESC, "Id" LIMIT 1""";
                    lookupCmd.Parameters.Add(new NpgsqlParameter("name", sortBy));
                    await using var lookupReader = await lookupCmd.ExecuteReaderAsync();
                    if (await lookupReader.ReadAsync())
                    {
                        sortAttrId = lookupReader.GetInt32(0);
                        sortAttrType = (AttributeDataType)lookupReader.GetInt32(1);
                    }
                }

                if (sortAttrId != null)
                {
                    var direction = sortDescending ? "DESC" : "ASC";
                    orderClause = $"""
                        (SELECT av."{SortColumnFor(sortAttrType)}" FROM "MetaverseObjectAttributeValues" av
                         WHERE av."MetaverseObjectId" = m."Id" AND av."AttributeId" = @sortAttrId
                         LIMIT 1) {direction} NULLS LAST
                        """;
                    sortParam = new NpgsqlParameter("sortAttrId", sortAttrId.Value);
                }
                else
                {
                    // Unknown attribute name — fall back to default sort
                    orderClause = createdOrderClause;
                }
            }
        }

        var pageObjectIds = new List<Guid>();
        await using (var pageCmd = connection.CreateCommand())
        {
            pageCmd.CommandText = $"""
                SELECT m."Id"
                FROM "MetaverseObjects" m
                WHERE {whereClause}
                ORDER BY {orderClause}, m."Id"
                OFFSET @offset LIMIT @count
                """;
            foreach (var p in sharedParams)
                pageCmd.Parameters.Add(p.Clone());
            pageCmd.Parameters.Add(new NpgsqlParameter("offset", offset));
            pageCmd.Parameters.Add(new NpgsqlParameter("count", count));
            if (sortParam != null) pageCmd.Parameters.Add(sortParam);

            await using var reader = await pageCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                pageObjectIds.Add(reader.GetGuid(0));
        }

        // Object header query — fetch the base fields for the page objects
        var headerMap = new Dictionary<Guid, MetaverseObjectHeader>();
        await using var headerCmd = connection.CreateCommand();
        headerCmd.CommandText = """
            SELECT m."Id", m."Created", m."Status", m."TypeId", t."Name" AS "TypeName", t."PluralName" AS "TypePluralName", m."CachedDisplayName", m."LastUpdated"
            FROM "MetaverseObjects" m
            INNER JOIN "MetaverseObjectTypes" t ON m."TypeId" = t."Id"
            WHERE m."Id" = ANY(@objectIds)
            """;
        headerCmd.Parameters.Add(new NpgsqlParameter("objectIds", pageObjectIds.ToArray()));

        await using (var reader = await headerCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var header = new MetaverseObjectHeader
                {
                    Id = reader.GetGuid(0),
                    Created = reader.GetDateTime(1),
                    Status = (MetaverseObjectStatus)reader.GetInt32(2),
                    TypeId = reader.GetInt32(3),
                    TypeName = reader.GetString(4),
                    TypePluralName = reader.GetString(5),
                    CachedDisplayName = reader.IsDBNull(6) ? null : reader.GetString(6),
                    LastUpdated = reader.IsDBNull(7) ? null : reader.GetDateTime(7),
                    AttributeValues = []
                };
                headerMap[header.Id] = header;
            }
        }

        // Attribute value query — fetch and attach to headers
        await using var attrCmd = connection.CreateCommand();
        attrCmd.CommandText = """
            SELECT av."Id", av."MetaverseObjectId", av."AttributeId",
                   ma."Id" AS "AttrId", ma."Name" AS "AttrName", ma."Type" AS "AttrType", ma."AttributePlurality" AS "AttrPlurality",
                   av."StringValue", av."DateTimeValue", av."IntValue", av."LongValue", av."DecimalValue", av."BoolValue", av."GuidValue"
            FROM "MetaverseObjectAttributeValues" av
            INNER JOIN "MetaverseAttributes" ma ON av."AttributeId" = ma."Id"
            WHERE av."MetaverseObjectId" = ANY(@objectIds) AND av."AttributeId" = ANY(@attrIds)
            """;
        attrCmd.Parameters.Add(new NpgsqlParameter("objectIds", pageObjectIds.ToArray()));
        attrCmd.Parameters.Add(new NpgsqlParameter("attrIds", returnAttributeIds.ToArray()));

        await using (var reader = await attrCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var mvoId = reader.GetGuid(1);
                if (!headerMap.TryGetValue(mvoId, out var header))
                    continue;

                header.AttributeValues.Add(new MetaverseObjectAttributeValue
                {
                    Id = reader.GetGuid(0),
                    AttributeId = reader.GetInt32(2),
                    Attribute = new MetaverseAttribute
                    {
                        Id = reader.GetInt32(3),
                        Name = reader.GetString(4),
                        Type = (AttributeDataType)reader.GetInt32(5),
                        AttributePlurality = (AttributePlurality)reader.GetInt32(6)
                    },
                    StringValue = reader.IsDBNull(7) ? null : reader.GetString(7),
                    DateTimeValue = reader.IsDBNull(8) ? null : DateTimeAttributeValue.ToCanonical(reader.GetDateTime(8)),
                    IntValue = reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    LongValue = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                    DecimalValue = reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                    BoolValue = reader.IsDBNull(12) ? null : reader.GetBoolean(12),
                    GuidValue = reader.IsDBNull(13) ? null : reader.GetGuid(13)
                });
            }
        }

        // Preserve the sort order from the page query
        var results = pageObjectIds
            .Where(id => headerMap.ContainsKey(id))
            .Select(id => headerMap[id])
            .ToList();

        return (results, grossCount);
    }

    /// <summary>
    /// Gets a paginated list of Metaverse Objects with optional filtering by type, search query, or specific attribute value.
    /// </summary>
    /// <param name="page">The page number to retrieve (1-based).</param>
    /// <param name="pageSize">The number of items per page (max 100).</param>
    /// <param name="objectTypeId">Optional filter by object type ID.</param>
    /// <param name="searchQuery">Optional search query that filters by display name (case-insensitive, supports partial match).</param>
    /// <param name="sortDescending">Sort by created date descending (true) or ascending (false).</param>
    /// <param name="attributes">Optional list of attribute names to include in the response. Use "*" for all attributes.</param>
    /// <param name="filterAttributeName">Optional attribute name to filter by (must be used with filterAttributeValue).</param>
    /// <param name="filterAttributeValue">Optional attribute value to filter by (exact match, case-insensitive).</param>
    public async Task<PagedResultSet<MetaverseObjectHeader>> GetMetaverseObjectsAsync(
        int page,
        int pageSize,
        int? objectTypeId = null,
        string? searchQuery = null,
        bool sortDescending = true,
        IEnumerable<string>? attributes = null,
        string? filterAttributeName = null,
        string? filterAttributeValue = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        // Build the set of attribute names to include - always include DisplayName
        // Use "*" wildcard to include all attributes
        var includeAllAttributes = attributes?.Contains("*") == true;
        HashSet<string>? attributeNames = null;
        if (!includeAllAttributes)
        {
            attributeNames = new HashSet<string> { Constants.BuiltInAttributes.DisplayName };
            if (attributes != null)
            {
                // Attribute names ignore case (#2051), so each is resolved to the name JIM stores.
                foreach (var attr in attributes.Where(a => !string.IsNullOrWhiteSpace(a)))
                    attributeNames.Add(await ResolveMetaverseAttributeNameAsync(attr));
            }
        }

        // construct the base query
        var objects = Repository.Database.MetaverseObjects
            .AsSplitQuery()
            .Include(mo => mo.Type)
            .Include(mo => mo.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .AsQueryable();

        // filter by object type if specified
        if (objectTypeId.HasValue)
        {
            objects = objects.Where(q => q.Type.Id == objectTypeId.Value);
        }

        // filter by search query (searches display name attribute)
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchPattern = LikePattern.Contains(searchQuery);
            objects = objects.Where(q =>
                q.AttributeValues.Any(av =>
                    av.Attribute.Name == Constants.BuiltInAttributes.DisplayName &&
                    av.StringValue != null &&
                    EF.Functions.ILike(av.StringValue, searchPattern)));
        }

        // filter by specific attribute name and value (exact match, case-insensitive; not
        // EF.Functions.ILike, which treats %, _ and \ in the value as wildcards. EF translates
        // ToLower() to PostgreSQL's lower().) The attribute name ignores case too (#2051).
        if (!string.IsNullOrWhiteSpace(filterAttributeName) && filterAttributeValue != null)
        {
            filterAttributeName = await ResolveMetaverseAttributeNameAsync(filterAttributeName);
            objects = objects.Where(q =>
                q.AttributeValues.Any(av =>
                    av.Attribute.Name == filterAttributeName &&
                    av.StringValue != null &&
                    av.StringValue.ToLower() == filterAttributeValue.ToLower()));
        }

        // apply sorting
        objects = sortDescending
            ? objects.OrderByDescending(q => q.Created)
            : objects.OrderBy(q => q.Created);

        // get total count
        var grossCount = await objects.CountAsync();

        // apply pagination
        var offset = (page - 1) * pageSize;
        var results = await objects
            .Skip(offset)
            .Take(pageSize)
            .Select(d => new MetaverseObjectHeader
            {
                Id = d.Id,
                Created = d.Created,
                LastUpdated = d.LastUpdated,
                Status = d.Status,
                TypeId = d.Type.Id,
                TypeName = d.Type.Name,
                TypePluralName = d.Type.PluralName,
                AttributeValues = includeAllAttributes
                    ? d.AttributeValues.ToList()
                    : d.AttributeValues
                        .Where(av => attributeNames!.Contains(av.Attribute.Name))
                        .ToList()
            })
            .ToListAsync();

        var pagedResultSet = new PagedResultSet<MetaverseObjectHeader>
        {
            PageSize = pageSize,
            TotalResults = grossCount,
            CurrentPage = page,
            Results = results
        };

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let users try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> FindMetaverseObjectIdsByMatchValuesAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int take)
    {
        if (values.Count == 0 || take <= 0)
            return [];

        // Raw SQL: this runs once per object on the synchronisation join hot path (src/CLAUDE.md, "Worker Hot Path").
        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(BuildMatchValueLookupSql(valueType, caseSensitive), connection,
            (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction());
        AddMatchValueLookupParameters(command, metaverseObjectTypeId, metaverseAttributeId, valueType, values, take);

        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    /// <summary>
    /// The SQL behind <see cref="FindMetaverseObjectIdsByMatchValuesAsync"/>. Internal so a database test can
    /// <c>EXPLAIN</c> exactly what runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Equality only, never <c>LIKE</c>/<c>ILIKE</c>, so <c>%</c>, <c>_</c> and <c>\</c> in a value are literal. The
    /// case-insensitive form lowers both sides with PostgreSQL's own <c>lower()</c>, so .NET and PostgreSQL never
    /// disagree about a non-ASCII letter. It joins the sought values rather than comparing against an array built by a
    /// subquery, which would hide them from the planner; joined, each value seeks the
    /// <c>IX_MetaverseObjectAttributeValues_AttributeId_LowerStringValue</c> expression index, whose
    /// <c>"StringValue" IS NOT NULL</c> filter is repeated so the planner can use it.
    /// </para>
    /// <para>
    /// The matches are found first, in a materialised CTE, and only then ordered and limited. Ordering and limiting
    /// the scan itself invites an ordered walk of the attribute's every value in the hope of stopping early, which
    /// never happens when nothing matches: the common case before a projection, so a full scan per object.
    /// </para>
    /// </remarks>
    internal static string BuildMatchValueLookupSql(AttributeDataType valueType, bool caseSensitive) => $"""
        WITH matched AS MATERIALIZED (
            SELECT DISTINCT av."MetaverseObjectId"
            {MatchValueLookupFromWhere(valueType, caseSensitive)}
        )
        SELECT "MetaverseObjectId" FROM matched
        ORDER BY "MetaverseObjectId"
        LIMIT @take
        """;

    /// <summary>The count form of <see cref="BuildMatchValueLookupSql"/>, sharing its filter exactly.</summary>
    internal static string BuildMatchValueCountSql(AttributeDataType valueType, bool caseSensitive) => $"""
        SELECT COUNT(DISTINCT av."MetaverseObjectId")
        {MatchValueLookupFromWhere(valueType, caseSensitive)}
        """;

    private static string MatchValueLookupFromWhere(AttributeDataType valueType, bool caseSensitive)
    {
        var soughtJoin = valueType == AttributeDataType.Text && !caseSensitive
            ? @"JOIN unnest(@values) AS sought(value) ON lower(av.""StringValue"") = lower(sought.value)"
            : string.Empty;
        var comparison = valueType switch
        {
            // The lower-case condition changes no result (an exact match matches in lower case too); it is there so that
            // whichever text index the planner takes, the values drive the seek (see BuildMatchValueBatchLookupSql).
            AttributeDataType.Text when caseSensitive =>
                @"av.""StringValue"" = ANY(@values) AND lower(av.""StringValue"") = ANY(ARRAY(SELECT lower(v) FROM unnest(@values) AS v))",
            AttributeDataType.Text => @"av.""StringValue"" IS NOT NULL",
            AttributeDataType.Number => @"av.""IntValue"" = ANY(@values)",
            AttributeDataType.LongNumber => @"av.""LongValue"" = ANY(@values)",
            AttributeDataType.Decimal => @"av.""DecimalValue"" = ANY(@values)",
            AttributeDataType.Guid => @"av.""GuidValue"" = ANY(@values)",
            _ => throw new ArgumentOutOfRangeException(nameof(valueType), valueType, "Object Matching cannot compare this data type.")
        };

        // The type is checked against each matched value's own object, by primary key, in a correlated subquery the
        // planner cannot turn into a join (#2492). As a join, a type the statistics believe rare (every group of a
        // first Full Synchronisation, projected after the analyse that counted the people) led the plan: it walked
        // every object of the type and probed each one's values, so each lookup cost more than the last.
        return $"""
            FROM "MetaverseObjectAttributeValues" AS av
            {soughtJoin}
            WHERE av."AttributeId" = @attributeId
              AND {comparison}
              AND (SELECT mo."TypeId" FROM "MetaverseObjects" AS mo WHERE mo."Id" = av."MetaverseObjectId") = @typeId
            """;
    }

    /// <inheritdoc />
    public async Task<int> CountMetaverseObjectsByMatchValuesAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive)
    {
        if (values.Count == 0)
            return 0;

        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(BuildMatchValueCountSql(valueType, caseSensitive), connection,
            (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction());
        AddMatchValueLookupParameters(command, metaverseObjectTypeId, metaverseAttributeId, valueType, values, take: 0);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The most values one statement of <see cref="FindMetaverseObjectIdsByEachMatchValueAsync"/> seeks. A page's values
    /// for one key number at most a few times the page size, so this is one statement in practice; the bound keeps a
    /// very large page's parameter array, and the statement's working set, in proportion.
    /// </summary>
    internal const int MatchValueBatchChunkSize = 5000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<(object Value, Guid MetaverseObjectId)>> FindMetaverseObjectIdsByEachMatchValueAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int takePerValue)
    {
        if (values.Count == 0 || takePerValue <= 0)
            return [];

        // Raw SQL: this runs once per page and rule on the synchronisation join hot path (src/CLAUDE.md, "Worker Hot Path").
        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        var transaction = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();
        // JIT off for the statement (TransactionJit): a first Full Synchronisation runs it on statistics taken while the
        // table was empty, which cost each probe as though it read the attribute, and the estimate then crosses the JIT
        // thresholds. Measured at 200,000 values: 0.49 s compiling a statement that runs in 0.07 s, on every page.
        var sql = $"{TransactionJit.DisableSql};\n{BuildMatchValueBatchLookupSql(valueType, caseSensitive)}";

        var found = new List<(object Value, Guid MetaverseObjectId)>();
        foreach (var chunk in values.Chunk(MatchValueBatchChunkSize))
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            AddMatchValueLookupParameters(command, metaverseObjectTypeId, metaverseAttributeId, valueType, chunk, takePerValue);

            // Each row names its value by its position in the array sought, so the caller's own value object is handed
            // back: the database's copy may differ in case (Text ignoring case) or scale (Decimal).
            await using var reader = await command.ExecuteReaderAsync();
            if (!await TransactionJit.SkipDisableResultAsync(reader))
                throw new InvalidOperationException("The batched Object Matching lookup returned no result after turning JIT off.");
            while (await reader.ReadAsync())
                found.Add((chunk[(int)(reader.GetInt64(0) - 1)], reader.GetGuid(1)));
        }

        return found;
    }

    /// <summary>
    /// The SQL behind <see cref="FindMetaverseObjectIdsByEachMatchValueAsync"/>: the per-object lookup's filter
    /// (<see cref="BuildMatchValueLookupSql"/>), applied to each sought value separately, so each keeps its own first
    /// <c>@take</c> ids. Internal so a database test can <c>EXPLAIN</c> exactly what runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each value compares on the column its data type uses, as the per-object lookup does: Text ignoring case lowers both
    /// sides with PostgreSQL's <c>lower()</c> and repeats the expression index's <c>"StringValue" IS NOT NULL</c> filter.
    /// The type check is the same correlated subquery (#2492). As in the per-object lookup, the matches are found first,
    /// in a materialised CTE, and only then numbered and cut.
    /// </para>
    /// <para>
    /// Each value is looked up on its own, through the index, by a LATERAL subquery the planner may not flatten
    /// (<c>OFFSET 0</c>), as <c>CsoImportStateLookupByExternalIdsArm</c> does. Left as a join, the statement is costed
    /// on the statistics, and a first Full Synchronisation's are taken while the table is empty and then outgrown by the
    /// run's own projections: believing the attribute held about one value, the planner hashed every value it holds,
    /// and checked each one's type, for every page (measured at 200,000 values: 800,000 buffer reads and 0.66 s a page,
    /// against index probes for the 5,000 values sought). A probe per value costs the same whatever the table holds.
    /// </para>
    /// <para>
    /// Respecting case, the comparison carries a redundant <c>lower()</c> condition beside the exact one. Either text
    /// index can serve the lookup (both lead with the attribute), and with statistics taken while the table was empty
    /// the planner costs them the same. Given the lower-case index, the exact comparison alone could seek on nothing but
    /// the attribute and read every value it holds once per value sought (70 seconds for a page of 5,000 values against
    /// 200,000). With both conditions, whichever index it takes seeks on the value. The extra condition changes no
    /// result: an exact match matches in lower case too.
    /// </para>
    /// <para>
    /// Decimal is the exception, and stays a join: no index serves <c>"DecimalValue"</c>, so a probe per value would
    /// read the attribute once per value, where one hash of it per page is the least a lookup can read.
    /// </para>
    /// </remarks>
    internal static string BuildMatchValueBatchLookupSql(AttributeDataType valueType, bool caseSensitive)
    {
        var comparison = valueType switch
        {
            AttributeDataType.Text when caseSensitive => @"av.""StringValue"" = sought.value AND lower(av.""StringValue"") = lower(sought.value)",
            AttributeDataType.Text => @"lower(av.""StringValue"") = lower(sought.value) AND av.""StringValue"" IS NOT NULL",
            AttributeDataType.Number => @"av.""IntValue"" = sought.value",
            AttributeDataType.LongNumber => @"av.""LongValue"" = sought.value",
            AttributeDataType.Decimal => @"av.""DecimalValue"" = sought.value",
            AttributeDataType.Guid => @"av.""GuidValue"" = sought.value",
            _ => throw new ArgumentOutOfRangeException(nameof(valueType), valueType, "Object Matching cannot compare this data type.")
        };

        var typeCheck = @"(SELECT mo.""TypeId"" FROM ""MetaverseObjects"" AS mo WHERE mo.""Id"" = av.""MetaverseObjectId"") = @typeId";
        var matches = valueType == AttributeDataType.Decimal
            ? $"""
                SELECT DISTINCT sought.ordinal, av."MetaverseObjectId"
                FROM unnest(@values) WITH ORDINALITY AS sought(value, ordinal)
                JOIN "MetaverseObjectAttributeValues" AS av
                  ON av."AttributeId" = @attributeId
                 AND {comparison}
                WHERE {typeCheck}
                """
            : $"""
                SELECT DISTINCT sought.ordinal, held."MetaverseObjectId"
                FROM unnest(@values) WITH ORDINALITY AS sought(value, ordinal)
                CROSS JOIN LATERAL (
                    SELECT av."MetaverseObjectId"
                    FROM "MetaverseObjectAttributeValues" AS av
                    WHERE av."AttributeId" = @attributeId
                      AND {comparison}
                      AND {typeCheck}
                    OFFSET 0) AS held
                """;

        return $"""
            WITH matched AS MATERIALIZED (
            {matches}
            ),
            numbered AS (
                SELECT ordinal, "MetaverseObjectId",
                       row_number() OVER (PARTITION BY ordinal ORDER BY "MetaverseObjectId") AS position
                FROM matched
            )
            SELECT ordinal, "MetaverseObjectId" FROM numbered
            WHERE position <= @take
            ORDER BY ordinal, "MetaverseObjectId"
            """;
    }

    /// <summary>
    /// Binds the parameters <see cref="BuildMatchValueLookupSql"/> names, typing the value array by the attribute's
    /// data type. Internal for the same reason.
    /// </summary>
    internal static void AddMatchValueLookupParameters(
        NpgsqlCommand command, int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, int take)
    {
        command.Parameters.Add(new NpgsqlParameter("attributeId", NpgsqlDbType.Integer) { Value = metaverseAttributeId });
        command.Parameters.Add(new NpgsqlParameter("typeId", NpgsqlDbType.Integer) { Value = metaverseObjectTypeId });
        command.Parameters.Add(new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take });
        command.Parameters.Add(valueType switch
        {
            AttributeDataType.Text => new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.Cast<string>().ToArray() },
            AttributeDataType.Number => new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = values.Cast<int>().ToArray() },
            AttributeDataType.LongNumber => new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = values.Cast<long>().ToArray() },
            AttributeDataType.Decimal => new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = values.Cast<decimal>().ToArray() },
            AttributeDataType.Guid => new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = values.Cast<Guid>().ToArray() },
            _ => throw new ArgumentOutOfRangeException(nameof(valueType), valueType, "Object Matching cannot compare this data type.")
        });
    }

    /// <summary>
    /// Deletes a Metaverse Object from the database.
    /// </summary>
    /// <param name="metaverseObject">The Metaverse Object to delete.</param>
    /// <remarks>
    /// Each statement runs under its own <c>Mvo.Delete.*</c> span, matching the bulk deleter in
    /// <c>SyncRepository.DeleteMetaverseObjectsAsync</c> (#2669, Phase 0). Here <c>Mvo.Delete.UpdateTracker</c> is the
    /// joined objects' fix-up alone: EF Core brings the rest of the tracker into line itself, inside
    /// <c>Mvo.Delete.Delete</c>, whose <c>entriesWritten</c> counts every entry the save wrote, not only the object.
    /// </remarks>
    public async Task DeleteMetaverseObjectAsync(MetaverseObject metaverseObject)
    {
        using var deleteSpan = ActivitySource.StartActivity("Mvo.Delete");
        deleteSpan?.SetTag("mvoCount", 1);

        // One transaction for the whole deletion (Unique Value Generation, #242, Phase 6): the retirement below must
        // land with the deletion or not at all. A caller already inside a transaction keeps it; this joins it.
        await using var ownTransaction = Repository.Database.Database.CurrentTransaction == null
            ? await Repository.Database.Database.BeginTransactionAsync()
            : null;

        // Retire the object's generated values BEFORE it goes: its assignments are removed by the deletion's
        // foreign-key cascade, so once the object is deleted there is nothing left to read them from. The portal
        // and housekeeping callers record no synchronisation outcome, so what was retired is not returned here.
        using (var retireSpan = ActivitySource.StartActivity("Mvo.Delete.RetireGeneratedValues"))
        {
            var retirements = await RetiredGeneratedValueSql.RetireForMetaverseObjectsAsync(Repository.Database, [metaverseObject.Id]);
            retireSpan?.SetTag("retiredCount", retirements.Count);
        }

        // History naming the object (Activities, change records and the reference values in other objects' change
        // records) is left as it is: it names the object by plain id, with no foreign key, and keeps the id once it is
        // gone (#2669).

        // Null out FK reference in ConnectedSystemObjects to detach any CSOs still joined
        // to this MVO. Without this, SaveChangesAsync may try to flush tracked CSO modifications
        // that reference the now-deleted MVO, causing FK constraint violations when multiple
        // MVOs are deleted in the same batch.
        // Also update tracked entities in EF Core's change tracker to match the DB state,
        // otherwise SaveChangesAsync will try to write the stale FK value.
        // The join record (#348) goes with the join; JoinType and DateJoined are left as they always have been here.
        using (var detachSpan = ActivitySource.StartActivity("Mvo.Delete.DetachJoins"))
        {
            // A coverage row never outlives the join it was recorded under (#3170): cleared before the join is broken.
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"DELETE FROM ""ExportRuleCoverages"" WHERE ""ConnectedSystemObjectId"" IN (SELECT ""Id"" FROM ""ConnectedSystemObjects"" WHERE ""MetaverseObjectId"" = {0})",
                metaverseObject.Id);
            var rowsAffected = await Repository.Database.Database.ExecuteSqlRawAsync(
                @"UPDATE ""ConnectedSystemObjects"" SET ""MetaverseObjectId"" = NULL, ""JoinMethod"" = NULL, ""JoinSyncRuleId"" = NULL, ""JoinSyncRuleName"" = NULL, ""JoinObjectMatchingRuleId"" = NULL, ""JoinMatchValue"" = NULL WHERE ""MetaverseObjectId"" = {0}",
                metaverseObject.Id);
            detachSpan?.SetTag("rowsAffected", rowsAffected);
        }
        using (var trackerSpan = ActivitySource.StartActivity("Mvo.Delete.UpdateTracker"))
        {
            var clearedJoins = 0;
            foreach (var trackedCso in Repository.Database.ChangeTracker.Entries<ConnectedSystemObject>()
                .Where(e => e.Entity.MetaverseObjectId == metaverseObject.Id))
            {
                trackedCso.Entity.MetaverseObjectId = null;
                trackedCso.Entity.MetaverseObject = null;
                trackedCso.Entity.JoinMethod = null;
                trackedCso.Entity.JoinSyncRuleId = null;
                trackedCso.Entity.JoinSyncRuleName = null;
                trackedCso.Entity.JoinObjectMatchingRuleId = null;
                trackedCso.Entity.JoinMatchValue = null;
                clearedJoins++;
            }
            trackerSpan?.SetTag("clearedJoinCount", clearedJoins);
        }

        // Reference attribute values on other MVOs that point to this MVO: valueless rows are
        // deleted, payload-carrying rows have their reference nulled, and tracked instances are
        // surgically detached (#1019). Without the null-out half, deleting an MVO that is referenced
        // (e.g. as a Manager) would violate the FK constraint on
        // MetaverseObjectAttributeValues.ReferenceValueId. Live data only: a change record's value naming this object
        // ("Manager was set to Alice") keeps the id (#2669).
        using (var cleanSpan = ActivitySource.StartActivity("Mvo.Delete.CleanReferenceRows"))
        {
            var (rowsDeleted, rowsCleared) = await MetaverseReferenceRowCleanup.CleanUpReferencesToDeletedMvosAsync(Repository.Database, [metaverseObject.Id]);
            cleanSpan?.SetTag("rowsDeleted", rowsDeleted);
            cleanSpan?.SetTag("rowsCleared", rowsCleared);
        }

        using (var deleteStatementSpan = ActivitySource.StartActivity("Mvo.Delete.Delete"))
        {
            Repository.Database.MetaverseObjects.Remove(metaverseObject);
            var entriesWritten = await Repository.Database.SaveChangesAsync();
            deleteStatementSpan?.SetTag("entriesWritten", entriesWritten);
        }

        if (ownTransaction != null)
        {
            using (ActivitySource.StartActivity("Mvo.Delete.Commit"))
                await ownTransaction.CommitAsync();
        }
    }

    /// <summary>
    /// Explicitly loads the AttributeValues (and their Attribute navigation) for an MVO
    /// that was queried without them. Used to capture final attribute state before deletion.
    /// </summary>
    /// <param name="metaverseObject">The MVO to load attribute values for.</param>
    public async Task LoadMetaverseObjectAttributeValuesAsync(MetaverseObject metaverseObject)
    {
        await Repository.Database.Entry(metaverseObject)
            .Collection(mvo => mvo.AttributeValues)
            .Query()
            .Include(av => av.Attribute)
            .LoadAsync();
    }

    /// <inheritdoc />
    public async Task SetDeletedMetaverseObjectIdAsync(Guid changeId, Guid metaverseObjectId)
    {
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjectChanges"" SET ""DeletedMetaverseObjectId"" = {0} WHERE ""Id"" = {1}",
            metaverseObjectId, changeId);
    }

    /// <summary>
    /// Gets Metaverse Objects that are eligible for automatic deletion based on deletion rules.
    /// Returns MVOs where:
    /// - Origin = Projected (not Internal - protects admin accounts)
    /// - Type.DeletionRule = WhenLastConnectorDisconnected (requires no remaining CSOs)
    ///   OR Type.DeletionRule = WhenAuthoritativeSourceDisconnected (may still have CSOs)
    /// - LastConnectorDisconnectedDate + DeletionGracePeriod less than or equal to now
    /// </summary>
    public async Task<List<MetaverseObject>> GetMetaverseObjectsEligibleForDeletionAsync(int maxResults = 100)
    {
        var now = DateTime.UtcNow;

        var eligibleObjects = await Repository.Database.MetaverseObjects
            .AsSplitQuery()
            .Include(mvo => mvo.Type)
            .Include(mvo => mvo.ConnectedSystemObjects)
            .Where(mvo =>
                // Must be a projected object (not internal like admin accounts)
                mvo.Origin == MetaverseObjectOrigin.Projected &&
                mvo.Type != null &&
                // Must have been marked for deletion (has a last connector disconnected date)
                mvo.LastConnectorDisconnectedDate != null &&
                // Must match a supported automatic deletion rule
                (
                    // WhenLastConnectorDisconnected: all CSOs must be gone
                    (mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenLastConnectorDisconnected &&
                     !mvo.ConnectedSystemObjects.Any()) ||
                    // WhenAuthoritativeSourceDisconnected: authoritative source triggered deletion,
                    // MVO may still have remaining target CSOs (housekeeping will handle their export deletion)
                    mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected
                ) &&
                // Grace period must have elapsed (or no grace period configured)
                (mvo.Type.DeletionGracePeriod == null ||
                 mvo.Type.DeletionGracePeriod == TimeSpan.Zero ||
                 mvo.LastConnectorDisconnectedDate.Value + mvo.Type.DeletionGracePeriod.Value <= now))
            .OrderBy(mvo => mvo.LastConnectorDisconnectedDate)
            .Take(maxResults)
            .ToListAsync();

        return eligibleObjects;
    }

    /// <summary>
    /// Builds the single query deciding which MVOs the specified Connected System's deletion orphans.
    /// Shared by <see cref="GetMvosOrphanedByConnectedSystemDeletionAsync"/> (execution) and
    /// <see cref="GetMvosOrphanedByConnectedSystemDeletionCountAsync"/> (the deletion preview) so the two
    /// can never disagree (#119). An MVO qualifies when it is Projected, not already pending deletion,
    /// and its type's deletion rule is triggered by the system's removal:
    /// - WhenLastConnectorDisconnected: every joined CSO belongs to the system being deleted.
    /// - WhenAuthoritativeSourceDisconnected with the deleted system listed as a source: Specific mode
    ///   triggers on any listed source's removal; All mode triggers only when no OTHER listed source
    ///   still holds a joined CSO. An empty source list falls back to WhenLastConnectorDisconnected
    ///   semantics, matching SyncEngine.EvaluateMvoDeletionRule.
    /// </summary>
    private IQueryable<MetaverseObject> QueryMvosOrphanedByConnectedSystemDeletion(int connectedSystemId)
    {
        return Repository.Database.MetaverseObjects
            .Where(mvo =>
                // Must be a projected object (not internal like admin accounts)
                mvo.Origin == MetaverseObjectOrigin.Projected &&
                mvo.Type != null &&
                // Must not already be pending deletion: an earlier decision's trigger fields and policy
                // snapshot stand, and the marking UPDATE skips such rows, so counts stay in agreement
                mvo.LastConnectorDisconnectedDate == null &&
                // Must have at least one CSO in the system being deleted
                mvo.ConnectedSystemObjects.Any(cso => cso.ConnectedSystemId == connectedSystemId) &&
                (
                    // WhenLastConnectorDisconnected: must NOT have any CSOs in OTHER Connected Systems
                    (mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenLastConnectorDisconnected &&
                     !mvo.ConnectedSystemObjects.Any(cso => cso.ConnectedSystemId != connectedSystemId)) ||
                    // WhenAuthoritativeSourceDisconnected (#119): mode-aware trigger semantics
                    (mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected &&
                     (
                         // No sources configured: fall back to WhenLastConnectorDisconnected semantics,
                         // matching the sync engine's empty-list fallback
                         (mvo.Type.DeletionTriggerConnectedSystemIds.Count == 0 &&
                          !mvo.ConnectedSystemObjects.Any(cso => cso.ConnectedSystemId != connectedSystemId)) ||
                         // The deleted system must be a listed source; Specific mode then triggers
                         // outright, All mode only when no other listed source retains a joined CSO
                         (mvo.Type.DeletionTriggerConnectedSystemIds.Contains(connectedSystemId) &&
                          (mvo.Type.DeletionTriggerMode == AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect ||
                           !mvo.ConnectedSystemObjects.Any(cso =>
                               cso.ConnectedSystemId != connectedSystemId &&
                               mvo.Type.DeletionTriggerConnectedSystemIds.Contains(cso.ConnectedSystemId))))
                     ))
                ));
    }

    public async Task<List<MetaverseObject>> GetMvosOrphanedByConnectedSystemDeletionAsync(int connectedSystemId)
    {
        // The Type and CSO navigations feed decision-time policy snapshot building in the caller.
        var orphanedMvos = await QueryMvosOrphanedByConnectedSystemDeletion(connectedSystemId)
            .AsSplitQuery()
            .Include(mvo => mvo.Type)
            .Include(mvo => mvo.ConnectedSystemObjects)
            .ToListAsync();

        return orphanedMvos;
    }

    public async Task<int> GetMvosOrphanedByConnectedSystemDeletionCountAsync(int connectedSystemId)
    {
        return await QueryMvosOrphanedByConnectedSystemDeletion(connectedSystemId).CountAsync();
    }

    public async Task<int> GetMvosOrphanedByConnectedSystemDeletionWithGracePeriodCountAsync(int connectedSystemId)
    {
        return await QueryMvosOrphanedByConnectedSystemDeletion(connectedSystemId)
            .CountAsync(mvo => mvo.Type!.DeletionGracePeriod != null && mvo.Type.DeletionGracePeriod > TimeSpan.Zero);
    }

    public async Task<int> GetMvosJoinedToOtherConnectedSystemsCountAsync(int connectedSystemId)
    {
        return await Repository.Database.MetaverseObjects
            .CountAsync(mvo => mvo.ConnectedSystemObjects.Any(cso => cso.ConnectedSystemId == connectedSystemId) &&
                               mvo.ConnectedSystemObjects.Any(cso => cso.ConnectedSystemId != connectedSystemId));
    }

    public async Task<int> MarkMvosAsDisconnectedAsync(IEnumerable<Guid> mvoIds, int deletionTriggeredBySystemId, string deletionTriggeredBySystemName, string? deletionPolicySnapshotJson)
    {
        var mvoIdList = mvoIds.ToList();
        if (mvoIdList.Count == 0)
            return 0;

        var now = DateTime.UtcNow;

        // Use raw SQL for efficiency with large numbers of MVOs. This is a deliberately narrow
        // status-mark update (see the raw SQL column list rules), recording the deletion markers the
        // worker path sets via MarkMvoForDeletionAsync: the disconnection date, the triggering system
        // (id plus name snapshot) and the decision-time policy snapshot (#119).
        var rowsAffected = await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjects""
              SET ""LastConnectorDisconnectedDate"" = {0},
                  ""DeletionTriggeredBySystemId"" = {1},
                  ""DeletionTriggeredBySystemName"" = {2},
                  ""DeletionPolicySnapshotJson"" = {3}
              WHERE ""Id"" = ANY({4})
                AND ""LastConnectorDisconnectedDate"" IS NULL",
            now,
            deletionTriggeredBySystemId,
            deletionTriggeredBySystemName,
            BulkSqlHelpers.NullableParam(deletionPolicySnapshotJson, NpgsqlTypes.NpgsqlDbType.Text),
            mvoIdList.ToArray());

        return rowsAffected;
    }

    /// <inheritdoc />
    public async Task<int> MarkMvosAsDisconnectedWithNoTriggerAsync(IReadOnlyCollection<(Guid MetaverseObjectId, Guid SchedulingItemId)> markings, ActivityInitiatorType initiatedByType, Guid? initiatedById, string? initiatedByName, string? deletionPolicySnapshotJson)
    {
        if (markings.Count == 0)
            return 0;

        var mvoIds = markings.Select(marking => marking.MetaverseObjectId).ToArray();
        var schedulingItemIds = markings.Select(marking => marking.SchedulingItemId).ToArray();

        var now = DateTime.UtcNow;

        // The state-convergent zero-join pass's sibling of MarkMvosAsDisconnectedAsync above: there is no
        // triggering system to record (the object simply holds no connector at all), so that pair is left
        // NULL and the initiator triad from the run's Activity is recorded instead, mirroring the worker
        // path's MarkMvoForDeletionAsync for a synchronisation-triggered marking.
        if (Repository.Database.Database.IsRelational())
        {
            // Each object carries its own scheduling item, so the two arrays are unnested side by side (#1811).
            return await Repository.Database.Database.ExecuteSqlRawAsync(
                @"UPDATE ""MetaverseObjects"" AS m
                  SET ""LastConnectorDisconnectedDate"" = {0},
                      ""DeletionTriggeredBySystemId"" = NULL,
                      ""DeletionTriggeredBySystemName"" = NULL,
                      ""DeletionInitiatedByType"" = {1},
                      ""DeletionInitiatedById"" = {2},
                      ""DeletionInitiatedByName"" = {3},
                      ""DeletionPolicySnapshotJson"" = {4},
                      ""DeletionScheduledByRunProfileExecutionItemId"" = marking.scheduling_item_id
                  FROM unnest({5}::uuid[], {6}::uuid[]) AS marking(mvo_id, scheduling_item_id)
                  WHERE m.""Id"" = marking.mvo_id
                    AND m.""LastConnectorDisconnectedDate"" IS NULL",
                now,
                (int)initiatedByType,
                BulkSqlHelpers.NullableParam(initiatedById, NpgsqlTypes.NpgsqlDbType.Uuid),
                BulkSqlHelpers.NullableParam(initiatedByName, NpgsqlTypes.NpgsqlDbType.Text),
                BulkSqlHelpers.NullableParam(deletionPolicySnapshotJson, NpgsqlTypes.NpgsqlDbType.Text),
                mvoIds,
                schedulingItemIds);
        }

        // The in-memory test provider does not support raw SQL; narrow tracked fallback with the same
        // idempotency (skip anything already pending deletion) and the same fields written.
        var markedCount = 0;
        var schedulingItemIdsByMvoId = markings.ToDictionary(marking => marking.MetaverseObjectId, marking => marking.SchedulingItemId);
        foreach (var mvo in await Repository.Database.MetaverseObjects
                     .AsTracking()
                     .Where(m => mvoIds.Contains(m.Id) && m.LastConnectorDisconnectedDate == null)
                     .ToListAsync())
        {
            mvo.LastConnectorDisconnectedDate = now;
            mvo.DeletionTriggeredBySystemId = null;
            mvo.DeletionTriggeredBySystemName = null;
            mvo.DeletionInitiatedByType = initiatedByType;
            mvo.DeletionInitiatedById = initiatedById;
            mvo.DeletionInitiatedByName = initiatedByName;
            mvo.DeletionPolicySnapshotJson = deletionPolicySnapshotJson;
            mvo.DeletionScheduledByRunProfileExecutionItemId = schedulingItemIdsByMvoId[mvo.Id];
            markedCount++;
        }
        await Repository.Database.SaveChangesAsync();
        return markedCount;
    }

    /// <summary>
    /// Builds the single query deciding which MVOs the state-convergent zero-join pass (#1605) may mark:
    /// shared by <see cref="GetStateConvergentZeroJoinMetaverseObjectsAsync"/> so the query is written once.
    /// See the interface doc for the predicate.
    /// </summary>
    private IQueryable<MetaverseObject> QueryStateConvergentZeroJoinMetaverseObjects()
    {
        return Repository.Database.MetaverseObjects
            .Where(mvo =>
                mvo.Origin == MetaverseObjectOrigin.Projected &&
                mvo.Type != null &&
                mvo.LastConnectorDisconnectedDate == null &&
                !mvo.ConnectedSystemObjects.Any() &&
                (
                    mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenLastConnectorDisconnected ||
                    (mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected &&
                     (mvo.Type.DeletionTriggerConnectedSystemIds.Count == 0 ||
                      mvo.Type.DeletionTriggerMode == AuthoritativeSourceTriggerMode.AllSourcesDisconnect))
                ));
    }

    /// <inheritdoc />
    public async Task<List<MetaverseObject>> GetStateConvergentZeroJoinMetaverseObjectsAsync(Guid afterId, int take)
    {
        return await QueryStateConvergentZeroJoinMetaverseObjects()
            .Where(mvo => mvo.Id > afterId)
            .OrderBy(mvo => mvo.Id)
            .Include(mvo => mvo.Type)
            .Take(take)
            .ToListAsync();
    }

    public async Task<int> GetMetaverseObjectDeletionCandidateCountAsync(int metaverseObjectTypeId) =>
        await DeletionCandidateQuery(metaverseObjectTypeId).CountAsync();

    public IAsyncEnumerable<MetaverseObjectDeletionCandidate> StreamMetaverseObjectDeletionCandidates(int metaverseObjectTypeId) =>
        DeletionCandidateQuery(metaverseObjectTypeId)
            // Ordered so a preview re-run over unchanged data produces its groups in the same order, and so the
            // objects whose deletion is nearest lead the drill-down.
            .OrderBy(mvo => mvo.LastConnectorDisconnectedDate)
            .ThenBy(mvo => mvo.Id)
            .Select(mvo => new MetaverseObjectDeletionCandidate(
                mvo.Id,
                mvo.CachedDisplayName,
                mvo.LastConnectorDisconnectedDate!.Value,
                mvo.ConnectedSystemObjects.Any()))
            .AsAsyncEnumerable();

    /// <inheritdoc />
    /// <remarks>
    /// Read a page at a time and never as one open result set, because the previews that walk this run further statements on
    /// the same connection as they go: see <see cref="PagedByIdStream"/>.
    /// </remarks>
    public IAsyncEnumerable<MetaverseObject> StreamMetaverseObjectsOfType(int metaverseObjectTypeId) =>
        PagedByIdStream.ReadAsync(
            Repository.Database.MetaverseObjects
                .AsNoTracking()
                .Include(mvo => mvo.Type)
                .Include(mvo => mvo.AttributeValues)
                .Include(mvo => mvo.ConnectedSystemObjects)
                .Where(mvo => mvo.Type.Id == metaverseObjectTypeId),
            mvo => mvo.Id,
            (query, last) => query.Where(mvo => mvo.Id > last));

    /// <inheritdoc />
    public async Task<List<MetaverseObjectDisconnectionCandidate>> GetMetaverseObjectDisconnectionCandidatesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        ArgumentNullException.ThrowIfNull(metaverseObjectIds);

        if (metaverseObjectIds.Count == 0)
            return [];

        var ids = metaverseObjectIds as IList<Guid> ?? [.. metaverseObjectIds];
        return await Repository.Database.MetaverseObjects
            .Where(mvo => ids.Contains(mvo.Id))
            .Select(mvo => new MetaverseObjectDisconnectionCandidate(
                mvo.Id,
                mvo.CachedDisplayName,
                mvo.Type.Id,
                mvo.Type.Name,
                mvo.Origin,
                mvo.Type.DeletionRule,
                mvo.Type.DeletionTriggerMode,
                mvo.Type.DeletionGracePeriod,
                mvo.Type.DeletionTriggerConnectedSystemIds,
                // One entry per joined object, not per system: the engine counts remaining connectors at object
                // level, so collapsing a system holding two joined objects to one entry would make the first
                // disconnection look like the last.
                mvo.ConnectedSystemObjects.Select(cso => cso.ConnectedSystemId).ToList()))
            .ToListAsync();
    }

    /// <summary>
    /// The objects a change to one Metaverse Object Type's deletion settings could affect: its projected objects
    /// carrying a disconnection mark. The type's current rule is deliberately not part of the filter, because a
    /// proposal that switches the rule has to be evaluated against the objects the current rule ignores.
    /// </summary>
    private IQueryable<MetaverseObject> DeletionCandidateQuery(int metaverseObjectTypeId) =>
        Repository.Database.MetaverseObjects
            .Where(mvo =>
                mvo.Type.Id == metaverseObjectTypeId &&
                mvo.Origin == MetaverseObjectOrigin.Projected &&
                mvo.LastConnectorDisconnectedDate != null);

    public async Task<PagedResultSet<MetaverseObject>> GetMetaverseObjectsPendingDeletionAsync(
        int page,
        int pageSize,
        int? objectTypeId = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (results, totalCount) = await QueryMetaverseObjectsPendingDeletionByRangeAsync(
            objectTypeId, searchQuery: null, sortBy: null, sortDescending: false, offset, pageSize, includeTotalCount: true);

        return new PagedResultSet<MetaverseObject>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging cannot work without it. Stated
            // as an invariant rather than dereferenced, so the compiler and CodeQL both see a non-nullable value.
            TotalResults = totalCount ?? throw new InvalidOperationException(
                "The paged pending-deletion read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = results
        };
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<MetaverseObject>> GetMetaverseObjectsPendingDeletionRangeAsync(
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        int? objectTypeId = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment for
        // how 500 was derived.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (results, totalCount) = await QueryMetaverseObjectsPendingDeletionByRangeAsync(
            objectTypeId, searchQuery, sortBy, sortDescending, offset, count, includeTotalCount);

        return new RangeResultSet<MetaverseObject>
        {
            Results = results,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range pending-deletion reads: builds the filtered, sorted window of
    /// Metaverse Objects awaiting deletion for an absolute <paramref name="offset"/>/<paramref name="count"/>,
    /// and returns it alongside the total match count, or null for that total when
    /// <paramref name="includeTotalCount"/> is false. Callers own input validation and clamping; this method
    /// assumes sane values.
    /// </summary>
    private async Task<(List<MetaverseObject> Results, int? TotalResults)> QueryMetaverseObjectsPendingDeletionByRangeAsync(
        int? objectTypeId,
        string? searchQuery,
        string? sortBy,
        bool sortDescending,
        int offset,
        int count,
        bool includeTotalCount)
    {
        // Build base query for MVOs pending deletion, sharing the filter with the count and summary reads so all
        // three describe the same population (see FilterToPendingDeletion).
        var query = FilterToPendingDeletion(
            Repository.Database.MetaverseObjects
                .AsSplitQuery()
                .Include(mvo => mvo.Type)
                .Include(mvo => mvo.AttributeValues)
                .ThenInclude(av => av.Attribute)
                .Include(mvo => mvo.ConnectedSystemObjects),
            objectTypeId);

        // Case-insensitive search over the display name (via the denormalised cache, the same column the
        // display-name sort uses, so a search can never match an object the sort would misplace) and the
        // triggering Connected System's name. ToLower/Contains rather than ILike so the shared core stays
        // executable on the in-memory provider the unit tier uses.
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchLower = searchQuery.ToLower();
            query = query.Where(mvo =>
                (mvo.CachedDisplayName != null && mvo.CachedDisplayName.ToLower().Contains(searchLower)) ||
                (mvo.DeletionTriggeredBySystemName != null && mvo.DeletionTriggeredBySystemName.ToLower().Contains(searchLower)));
        }

        // Apply sorting. "eligible" orders by when each object becomes deletable (disconnection date plus its
        // type's grace period, translated to timestamp + interval); an absent grace period means eligible
        // immediately, i.e. at the disconnection date itself. The default is the disconnection date ascending:
        // soonest-scheduled first, matching the paged reader's historical order.
        var ordered = sortBy?.ToLower() switch
        {
            "displayname" => sortDescending
                ? query.OrderByDescending(mvo => mvo.CachedDisplayName)
                : query.OrderBy(mvo => mvo.CachedDisplayName),
            "type" => sortDescending
                ? query.OrderByDescending(mvo => mvo.Type.Name)
                : query.OrderBy(mvo => mvo.Type.Name),
            "eligible" => sortDescending
                ? query.OrderByDescending(mvo => mvo.LastConnectorDisconnectedDate + (mvo.Type.DeletionGracePeriod ?? TimeSpan.Zero))
                : query.OrderBy(mvo => mvo.LastConnectorDisconnectedDate + (mvo.Type.DeletionGracePeriod ?? TimeSpan.Zero)),
            _ => sortDescending
                ? query.OrderByDescending(mvo => mvo.LastConnectorDisconnectedDate)
                : query.OrderBy(mvo => mvo.LastConnectorDisconnectedDate)
        };

        // Deterministic tie-break: Skip/Take windows are only stable under a total order, and every sort key
        // above can tie (many objects disconnect in one run). Without it, PostgreSQL may order tied rows
        // differently per window, repeating some objects and skipping others as the reader scrolls.
        query = ordered.ThenBy(mvo => mvo.Id);

        // Count query. It scans every matching object rather than a window of them, so it is the expensive half
        // of this method at scale and is skipped entirely when the caller already holds the total. Sorting
        // cannot change how many objects match, so a caller only has to re-count when the filters change.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        var results = await query
            .Skip(offset)
            .Take(count)
            .ToListAsync();

        return (results, totalCount);
    }

    /// <inheritdoc />
    public async Task<int> GetMetaverseObjectsCountAsync(
        int? objectTypeId = null,
        string? searchQuery = null,
        string? filterAttributeName = null,
        string? filterAttributeValue = null)
    {
        // Build a lean count query: no Includes, no AsSplitQuery, no Select projections.
        var query = Repository.Database.MetaverseObjects.AsQueryable();

        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            query = query.Where(mo => mo.Type.Id == typeId);
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchPattern = LikePattern.Contains(searchQuery);
            query = query.Where(mo =>
                mo.AttributeValues.Any(av =>
                    av.Attribute.Name == Constants.BuiltInAttributes.DisplayName &&
                    av.StringValue != null &&
                    EF.Functions.ILike(av.StringValue, searchPattern)));
        }

        // Exact match, case-insensitive; see the comment in GetMetaverseObjectsAsync's equivalent filter above.
        if (!string.IsNullOrWhiteSpace(filterAttributeName) && filterAttributeValue != null)
        {
            filterAttributeName = await ResolveMetaverseAttributeNameAsync(filterAttributeName);
            query = query.Where(mo =>
                mo.AttributeValues.Any(av =>
                    av.Attribute.Name == filterAttributeName &&
                    av.StringValue != null &&
                    av.StringValue.ToLower() == filterAttributeValue.ToLower()));
        }

        return await query.CountAsync();
    }

    public async Task<int> GetMetaverseObjectsPendingDeletionCountAsync(int? objectTypeId = null)
    {
        return await FilterToPendingDeletion(Repository.Database.MetaverseObjects, objectTypeId).CountAsync();
    }

    /// <inheritdoc />
    public async Task<PendingDeletionStateCounts> GetMetaverseObjectsPendingDeletionStateCountsAsync(int? objectTypeId = null)
    {
        var pending = FilterToPendingDeletion(Repository.Database.MetaverseObjects, objectTypeId);

        // One instant for all three counts: taking DateTime.UtcNow per query would let an object's grace period
        // elapse between two of them, and the states would then no longer sum to the total.
        var now = DateTime.UtcNow;

        var total = await pending.CountAsync();

        // Still connected to something: the object is being deprovisioned and cannot be deleted yet, whatever its
        // grace period says.
        var deprovisioning = await pending.CountAsync(mvo => mvo.ConnectedSystemObjects.Any());

        // Disconnected, with a grace period that has not run out. Expressed as the stored disconnection date plus
        // the type's interval (which is what MetaverseObject.DeletionEligibleDate computes in memory), because the
        // eligible date is not a column; the same arithmetic backs the list's "eligible" sort.
        var awaitingGracePeriod = await pending.CountAsync(mvo =>
            !mvo.ConnectedSystemObjects.Any() &&
            mvo.Type.DeletionGracePeriod != null &&
            mvo.Type.DeletionGracePeriod > TimeSpan.Zero &&
            mvo.LastConnectorDisconnectedDate + mvo.Type.DeletionGracePeriod > now);

        return new PendingDeletionStateCounts
        {
            Total = total,
            Deprovisioning = deprovisioning,
            AwaitingGracePeriod = awaitingGracePeriod,
            // The three states partition the match set, so the remainder is exactly the objects housekeeping will
            // delete next pass: disconnected, and either past their grace period or given none. Derived rather
            // than counted so the four figures on the page can never disagree with each other.
            ReadyForDeletion = total - deprovisioning - awaitingGracePeriod
        };
    }

    /// <summary>
    /// Narrows a Metaverse Object query to those awaiting deletion, and to one Metaverse Object Type where asked.
    /// Every pending-deletion read shares this filter, so the list, its total and its summary always describe the
    /// same population; it matches the housekeeping eligibility rule set, including authoritative-source-scheduled
    /// objects that may retain target connectors during their grace period (#119).
    /// </summary>
    private static IQueryable<MetaverseObject> FilterToPendingDeletion(IQueryable<MetaverseObject> source, int? objectTypeId)
    {
        var query = source.Where(mvo =>
            // Must have LastConnectorDisconnectedDate set (pending deletion)
            mvo.LastConnectorDisconnectedDate != null &&
            // Must be projected (not internal admin accounts)
            mvo.Origin == MetaverseObjectOrigin.Projected &&
            // Must have an automatic deletion rule
            mvo.Type != null &&
            (mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenLastConnectorDisconnected ||
             mvo.Type.DeletionRule == MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected));

        if (objectTypeId.HasValue)
        {
            var objectTypeIdValue = objectTypeId.Value;
            query = query.Where(mvo => mvo.Type.Id == objectTypeIdValue);
        }

        return query;
    }

    /// <inheritdoc />
    public async Task CreateMetaverseObjectChangeAsync(MetaverseObjectChange change)
    {
        // The attribute is named by plain id (#2931); the working reference is not a relationship.
        foreach (var attributeChange in change.AttributeChanges)
            attributeChange.AttributeId = attributeChange.AttributeIdForWrite();
        Repository.Database.MetaverseObjectChanges.Add(change);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Inserts a MetaverseObjectChange and its attribute changes via raw SQL,
    /// bypassing the EF Core change tracker entirely. This avoids premature flushes
    /// of other tracked entities (e.g., CSOs with stale FK references to a deleted MVO)
    /// that would cause FK constraint violations during SaveChangesAsync.
    /// </summary>
    public async Task CreateMetaverseObjectChangeDirectAsync(MetaverseObjectChange change)
    {
        // Refuse an attribute row naming no saved attribute before anything is written (#2931).
        foreach (var attributeChange in change.AttributeChanges)
            attributeChange.RequiredAttributeIdForWrite();

        var changeId = TimeOrderedIds.New();
        change.Id = changeId;

        // The interpolated fragments are compile-time constant column lists, never user data.
        var insertChangeSql =
            $@"INSERT INTO ""MetaverseObjectChanges"" ({BulkSqlHelpers.ToQuotedList(MvoChangeBulkColumns.MetaverseObjectChanges)})
              VALUES ({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}}, {{6}}, {{7}}, {{8}}, {{9}}, {{10}}, {{11}}, {{12}}, {{13}}, {{14}}, {{15}})";
        var insertAttributeSql =
            $@"INSERT INTO ""MetaverseObjectChangeAttributes"" ({BulkSqlHelpers.ToQuotedList(MvoChangeBulkColumns.MetaverseObjectChangeAttributes)})
              VALUES ({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}})";
        var insertValueSql =
            $@"INSERT INTO ""MetaverseObjectChangeAttributeValues"" ({BulkSqlHelpers.ToQuotedList(MvoChangeBulkColumns.MetaverseObjectChangeAttributeValues)})
              VALUES ({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}}, {{6}}, {{7}}, {{8}}, {{9}}, {{10}}, {{11}}, {{12}}, {{13}}, {{14}}, {{15}})";

        // Parameters are ordered to match MvoChangeBulkColumns.MetaverseObjectChanges exactly.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            insertChangeSql,
            changeId,
            BulkSqlHelpers.NullableParam(change.MetaverseObjectId is { } metaverseObjectId && metaverseObjectId != Guid.Empty ? metaverseObjectId : null, NpgsqlTypes.NpgsqlDbType.Uuid),
            BulkSqlHelpers.NullableParam(change.ActivityRunProfileExecutionItem?.Id ?? change.ActivityRunProfileExecutionItemId, NpgsqlTypes.NpgsqlDbType.Uuid),
            change.ChangeTime,
            (int)change.ChangeType,
            (int)change.ChangeInitiatorType,
            (int)change.InitiatedByType,
            BulkSqlHelpers.NullableParam(change.InitiatedById, NpgsqlTypes.NpgsqlDbType.Uuid),
            BulkSqlHelpers.NullableParam(change.InitiatedByName, NpgsqlTypes.NpgsqlDbType.Text),
            BulkSqlHelpers.NullableParam(change.SyncRule?.Id ?? change.SyncRuleId, NpgsqlTypes.NpgsqlDbType.Integer),
            BulkSqlHelpers.NullableParam(change.SyncRuleName, NpgsqlTypes.NpgsqlDbType.Text),
            BulkSqlHelpers.NullableParam(change.DeletedObjectType?.Id ?? change.DeletedObjectTypeId, NpgsqlTypes.NpgsqlDbType.Integer),
            BulkSqlHelpers.NullableParam(change.DeletedMetaverseObjectId, NpgsqlTypes.NpgsqlDbType.Uuid),
            BulkSqlHelpers.NullableParam(change.DeletedObjectDisplayName, NpgsqlTypes.NpgsqlDbType.Text),
            BulkSqlHelpers.NullableParam(change.ActivityId, NpgsqlTypes.NpgsqlDbType.Uuid),
            BulkSqlHelpers.NullableParam(change.DeletedByRunProfileExecutionItemId, NpgsqlTypes.NpgsqlDbType.Uuid));

        // Insert attribute changes and their values
        foreach (var attrChange in change.AttributeChanges)
        {
            var attrChangeId = TimeOrderedIds.New();
            attrChange.Id = attrChangeId;

            // Parameters are ordered to match MvoChangeBulkColumns.MetaverseObjectChangeAttributes exactly.
            await Repository.Database.Database.ExecuteSqlRawAsync(
                insertAttributeSql,
                attrChangeId, changeId, attrChange.RequiredAttributeIdForWrite(),
                attrChange.AttributeName, (int)attrChange.AttributeType, (int)attrChange.AttributePlurality);

            foreach (var valueChange in attrChange.ValueChanges)
            {
                var valueChangeId = TimeOrderedIds.New();
                valueChange.Id = valueChangeId;

                // Parameters are ordered to match MvoChangeBulkColumns.MetaverseObjectChangeAttributeValues
                // exactly. The reference is a plain id (#2669).
                await Repository.Database.Database.ExecuteSqlRawAsync(
                    insertValueSql,
                    valueChangeId,
                    attrChangeId,
                    (int)valueChange.ValueChangeType,
                    BulkSqlHelpers.NullableParam(valueChange.StringValue, NpgsqlTypes.NpgsqlDbType.Text),
                    BulkSqlHelpers.NullableParam(BulkSqlHelpers.CanonicalDate(valueChange.DateTimeValue), NpgsqlTypes.NpgsqlDbType.TimestampTz),
                    BulkSqlHelpers.NullableParam(valueChange.IntValue, NpgsqlTypes.NpgsqlDbType.Integer),
                    BulkSqlHelpers.NullableParam(valueChange.LongValue, NpgsqlTypes.NpgsqlDbType.Bigint),
                    BulkSqlHelpers.NullableParam(valueChange.DecimalValue, NpgsqlTypes.NpgsqlDbType.Numeric),
                    BulkSqlHelpers.NullableParam(valueChange.ByteValueLength, NpgsqlTypes.NpgsqlDbType.Integer),
                    BulkSqlHelpers.NullableParam(valueChange.GuidValue, NpgsqlTypes.NpgsqlDbType.Uuid),
                    BulkSqlHelpers.NullableParam(valueChange.BoolValue, NpgsqlTypes.NpgsqlDbType.Boolean),
                    BulkSqlHelpers.NullableParam(valueChange.ReferenceValueId, NpgsqlTypes.NpgsqlDbType.Uuid),
                    BulkSqlHelpers.NullableParam(valueChange.ContributedBySyncRule?.Id ?? valueChange.ContributedBySyncRuleId, NpgsqlTypes.NpgsqlDbType.Integer),
                    BulkSqlHelpers.NullableParam(valueChange.ContributedBySyncRuleName, NpgsqlTypes.NpgsqlDbType.Text),
                    BulkSqlHelpers.NullableParam(valueChange.ContributedByKind.HasValue ? (int?)valueChange.ContributedByKind.Value : null, NpgsqlTypes.NpgsqlDbType.Integer),
                    BulkSqlHelpers.NullableParam(valueChange.ContributedByClaimType, NpgsqlTypes.NpgsqlDbType.Text));
            }
        }
    }

    /// <inheritdoc />
    public async Task<(List<MetaverseObjectChange> Items, int TotalCount)> GetDeletedMvoChangesAsync(
        int? objectTypeId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? displayNameSearch = null,
        int page = 1,
        int pageSize = 50)
    {
        if (page < 1)
            page = 1;

        var offset = (page - 1) * pageSize;
        var (items, totalCount) = await QueryDeletedMvoChangesByRangeAsync(
            objectTypeId, fromDate, toDate, displayNameSearch, offset, pageSize, includeTotalCount: true);

        // The count was requested above, so it is always present here; paging cannot work without it. Stated as
        // an invariant rather than dereferenced, so the compiler and CodeQL both see a non-nullable value.
        return (items, totalCount ?? throw new InvalidOperationException(
            "The paged deleted Metaverse Object change read asked for the total match count and did not receive one."));
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<MetaverseObjectChange>> GetDeletedMvoChangesRangeAsync(
        int offset,
        int count,
        int? objectTypeId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? displayNameSearch = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment for
        // how 500 was derived.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (items, totalCount) = await QueryDeletedMvoChangesByRangeAsync(
            objectTypeId, fromDate, toDate, displayNameSearch, offset, count, includeTotalCount);

        return new RangeResultSet<MetaverseObjectChange>
        {
            Results = items,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range deleted Metaverse Object change reads: builds the filtered window of
    /// deletion records for an absolute <paramref name="offset"/>/<paramref name="count"/>, ordered by deletion
    /// time newest first, and returns it alongside the total match count, or null for that total when
    /// <paramref name="includeTotalCount"/> is false. Callers own input validation and clamping; this method
    /// assumes sane values.
    /// </summary>
    private async Task<(List<MetaverseObjectChange> Items, int? TotalCount)> QueryDeletedMvoChangesByRangeAsync(
        int? objectTypeId,
        DateTime? fromDate,
        DateTime? toDate,
        string? displayNameSearch,
        int offset,
        int count,
        bool includeTotalCount)
    {
        // A deletion record whose object no longer exists, asked of the object table rather than the record's id, which
        // stays set once deletions stop clearing it (#2669).
        var query = Repository.Database.MetaverseObjectChanges
            .Where(c => c.ChangeType == ObjectChangeType.Deleted &&
                        !Repository.Database.MetaverseObjects.Any(m => m.Id == c.MetaverseObjectId));

        // Apply filters
        if (objectTypeId.HasValue)
        {
            var objectTypeIdValue = objectTypeId.Value;
            query = query.Where(c => c.DeletedObjectTypeId == objectTypeIdValue);
        }

        if (fromDate.HasValue)
        {
            var fromDateValue = fromDate.Value;
            query = query.Where(c => c.ChangeTime >= fromDateValue);
        }

        if (toDate.HasValue)
        {
            var toDateValue = toDate.Value;
            query = query.Where(c => c.ChangeTime <= toDateValue);
        }

        // Case-insensitive for user convenience, matching the other list searches.
        if (!string.IsNullOrWhiteSpace(displayNameSearch))
        {
            var searchPattern = LikePattern.Contains(displayNameSearch);
            query = query.Where(c =>
                c.DeletedObjectDisplayName != null &&
                EF.Functions.ILike(c.DeletedObjectDisplayName, searchPattern));
        }

        // Count query. It scans every matching record rather than a window of them, so it is the expensive half
        // of this method at scale and is skipped entirely when the caller already holds the total.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        // Apply the fixed newest-first ordering and the window
        var items = await query
            .OrderByDescending(c => c.ChangeTime)
            .Skip(offset)
            .Take(count)
            .Include(c => c.DeletedObjectType)
            .ToListAsync();

        return (items, totalCount);
    }

    /// <inheritdoc />
    public async Task<MetaverseObjectChange?> GetDeletedMvoChangeAsync(Guid deletedMetaverseObjectId)
    {
        // Ordered rather than a bare FirstOrDefault: an object has one Deleted record in practice, but a
        // deterministic pick beats an arbitrary one if that ever stops holding, and the deep link must not
        // open a different record on refresh. DeletedObjectType is included because the dialog names it.
        // Matched on the subject id or the deleted-object id until the second is retired (#2669).
        return await Repository.Database.MetaverseObjectChanges
            .Where(c => c.ChangeType == ObjectChangeType.Deleted
                        && (c.DeletedMetaverseObjectId == deletedMetaverseObjectId || c.MetaverseObjectId == deletedMetaverseObjectId)
                        && !Repository.Database.MetaverseObjects.Any(m => m.Id == deletedMetaverseObjectId))
            .OrderByDescending(c => c.ChangeTime)
            .ThenByDescending(c => c.Id)
            .Include(c => c.DeletedObjectType)
            .FirstOrDefaultAsync();
    }

    /// <inheritdoc />
    public async Task<ContributedValuesSummary> GetContributedValuesSummaryAsync(int syncRuleId, int? metaverseAttributeId = null)
    {
        // An Accumulate attribute's values are never recalled, so they are no part of a recall's impact (#3059).
        var query = Repository.Database.MetaverseObjectAttributeValues
            .Where(av => av.ContributedBySyncRuleId == syncRuleId &&
                         av.Attribute.ContributionMode != AttributeContributionMode.Accumulate);

        if (metaverseAttributeId.HasValue)
        {
            var attributeId = metaverseAttributeId.Value;
            query = query.Where(av => av.AttributeId == attributeId);
        }

        var attributes = await query
            .GroupBy(av => new { av.AttributeId, av.Attribute.Name })
            .Select(g => new ContributedValuesAttributeSummary
            {
                AttributeId = g.Key.AttributeId,
                AttributeName = g.Key.Name,
                ValueCount = g.Count(),
                ObjectCount = g.Select(av => av.MetaverseObject.Id).Distinct().Count()
            })
            .OrderBy(a => a.AttributeName)
            .ToListAsync();

        // A separate distinct count across the whole match set: an object contributed to on several
        // attributes counts once, so this is not the sum of the per-attribute object counts.
        var totalObjects = attributes.Count == 0
            ? 0
            : await query.Select(av => av.MetaverseObject.Id).Distinct().CountAsync();

        return new ContributedValuesSummary { Attributes = attributes, TotalObjects = totalObjects };
    }

    /// <inheritdoc />
    public async Task<(int ValueCount, int ObjectCount)> GetContributedValueCountsByConnectedSystemAsync(int connectedSystemId)
    {
        // Select by the rule-provenance join, not the denormalised ContributedBySystemId: severed values
        // (rule link cleared, system record retained, #1537) are permanently exempt from recall and must
        // not be stated as deprovisioning impact.
        // Accumulate values are kept by every recall, so they are not deprovisioning impact either (#3059).
        var query = Repository.Database.MetaverseObjectAttributeValues
            .Where(av => av.ContributedBySyncRuleId != null &&
                         av.Attribute.ContributionMode != AttributeContributionMode.Accumulate &&
                         Repository.Database.SyncRules
                             .Where(sr => sr.ConnectedSystemId == connectedSystemId)
                             .Select(sr => sr.Id)
                             .Contains(av.ContributedBySyncRuleId.Value));

        var valueCount = await query.CountAsync();

        // A distinct count across the whole match set: an object contributed to on several attributes
        // counts once. Skipped when there are no values at all.
        var objectCount = valueCount == 0
            ? 0
            : await query.Select(av => av.MetaverseObject.Id).Distinct().CountAsync();

        return (valueCount, objectCount);
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(int syncRuleId)
    {
        // An object holding only Accumulate values from the rule has nothing to recall (#3059).
        return await Repository.Database.MetaverseObjectAttributeValues
            .Where(av => av.ContributedBySyncRuleId == syncRuleId &&
                         av.Attribute.ContributionMode != AttributeContributionMode.Accumulate)
            .Select(av => av.MetaverseObject.Id)
            .Distinct()
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(int syncRuleId, int connectedSystemId)
    {
        // Mirrors GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync, adding a NOT EXISTS join-absence
        // predicate: a candidate object must hold no Connected System Object of the cleared system. EF Core
        // translates the negated Any() to a parameterised NOT EXISTS; the in-memory test provider cannot
        // honour this faithfully (no real foreign keys), so this method needs RequiresPostgres coverage.
        return await Repository.Database.MetaverseObjectAttributeValues
            .Where(av => av.ContributedBySyncRuleId == syncRuleId &&
                         av.Attribute.ContributionMode != AttributeContributionMode.Accumulate)
            .Where(av => !Repository.Database.ConnectedSystemObjects
                .Any(cso => cso.MetaverseObjectId == av.MetaverseObject.Id && cso.ConnectedSystemId == connectedSystemId))
            .Select(av => av.MetaverseObject.Id)
            .Distinct()
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<int> SeverContributedValueProvenanceAsync(int syncRuleId, int? metaverseAttributeId = null)
    {
        var query = Repository.Database.MetaverseObjectAttributeValues
            .Where(av => av.ContributedBySyncRuleId == syncRuleId);

        if (metaverseAttributeId.HasValue)
        {
            var attributeId = metaverseAttributeId.Value;
            query = query.Where(av => av.AttributeId == attributeId);
        }

        // ContributedBySystemId is deliberately left standing: severing mirrors what rule deletion's
        // ON DELETE SET NULL produces, and the denormalised system record is what survives that too.
        if (Repository.Database.Database.IsRelational())
        {
            // Single set-based UPDATE; same relational/in-memory split as ApiKeyRepository.StampUsageAsync.
            return await query.ExecuteUpdateAsync(setters => setters
                .SetProperty(av => av.ContributedBySyncRuleId, (int?)null));
        }

        // The in-memory test provider does not support ExecuteUpdateAsync; tracked fallback with the same semantics.
        var values = await query.AsTracking().ToListAsync();
        foreach (var value in values)
            value.ContributedBySyncRuleId = null;
        await Repository.Database.SaveChangesAsync();
        return values.Count;
    }

    /// <inheritdoc />
    public async Task<List<MvoChangeHistoryDto>> GetDeletedMvoChangeHistoryAsync(Guid changeId)
    {
        var targetChange = await Repository.Database.MetaverseObjectChanges
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == changeId);

        if (targetChange == null)
            return [];

        // The deleted object's history is read by its id (#2669): the deletion record's subject id, or the deleted-object
        // id, which carries it until that column is retired. A deletion re-keys the object's earlier records onto the
        // deleted-object id today and will leave them on the subject id once it stops rewriting history, so both are
        // matched. Projected as change history projects a live object's changes, so each attribute brings its first
        // values and its total rather than every value of a large group (#2498).
        var objectId = targetChange.MetaverseObjectId ?? targetChange.DeletedMetaverseObjectId;
        var history = objectId is { } id
            ? await Repository.Database.MetaverseObjectChanges
                .AsNoTracking()
                .Where(c => c.MetaverseObjectId == id || c.DeletedMetaverseObjectId == id || c.Id == changeId)
                .OrderByDescending(c => c.ChangeTime)
                .Select(MvoChangeHistoryProjection)
                .ToListAsync()
            : await Repository.Database.MetaverseObjectChanges
                .AsNoTracking()
                .Where(c => c.Id == changeId)
                .Select(MvoChangeHistoryProjection)
                .ToListAsync();

        await CompleteChangeHistoryAsync(history);
        return history;
    }

    public async Task<PagedResultSet<MetaverseObjectAttributeValue>> GetAttributeValuesPagedAsync(
        Guid metaverseObjectId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null)
    {
        var (values, totalCount) = await QueryAttributeValuesByRangeAsync(
            metaverseObjectId, attributeName, (page - 1) * pageSize, pageSize, searchText, includeTotalCount: true);

        return new PagedResultSet<MetaverseObjectAttributeValue>
        {
            Results = values,
            // The count was requested above, so it is always present here; paging cannot work without it.
            TotalResults = totalCount ?? throw new InvalidOperationException(
                "The paged attribute value read asked for the total match count and did not receive one."),
            CurrentPage = page,
            PageSize = pageSize
        };
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<MetaverseObjectAttributeValue>> GetAttributeValuesRangeAsync(
        Guid metaverseObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment for
        // how 500 was derived.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (values, totalCount) = await QueryAttributeValuesByRangeAsync(
            metaverseObjectId, attributeName, offset, count, searchText, includeTotalCount);

        return new RangeResultSet<MetaverseObjectAttributeValue>
        {
            Results = values,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// Resolves a Metaverse Attribute name as given (an API filter, a PowerShell parameter) to the name JIM stores, so
    /// configuration names ignore case (#2051) while the query that follows still compares the indexed column exactly.
    /// A name no attribute answers to is returned unchanged, so it simply matches nothing.
    /// </summary>
    private async Task<string> ResolveMetaverseAttributeNameAsync(string name)
    {
        var nameLower = name.ToLowerInvariant();
        var candidates = await Repository.Database.MetaverseAttributes
            .Where(a => a.Name.ToLower() == nameLower)
            .Select(a => a.Name)
            .ToListAsync();
        return ConfigurationName.Resolve(candidates, name) ?? name;
    }

    /// <summary>
    /// Shared core for the paged and range Metaverse Object attribute value reads: one object's values for one
    /// attribute, optionally narrowed by a case-insensitive search over the stored value and the referenced
    /// object's own values, ordered by id and windowed by absolute <paramref name="offset"/> and
    /// <paramref name="count"/>, alongside the total match count (or null for that total when
    /// <paramref name="includeTotalCount"/> is false). Shared so the two reads can never disagree on which
    /// values match; callers own input validation and clamping.
    /// </summary>
    private async Task<(List<MetaverseObjectAttributeValue> Results, int? TotalResults)> QueryAttributeValuesByRangeAsync(
        Guid metaverseObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText,
        bool includeTotalCount)
    {
        // Attribute names ignore case (#2051).
        attributeName = await ResolveMetaverseAttributeNameAsync(attributeName);
        IQueryable<MetaverseObjectAttributeValue> Matching(IQueryable<MetaverseObjectAttributeValue> source)
        {
            source = source.Where(av => av.Attribute.Name == attributeName);
            if (string.IsNullOrWhiteSpace(searchText))
                return source;

            var search = searchText.ToLowerInvariant();
            return source.Where(av =>
                (av.StringValue != null && av.StringValue.ToLower().Contains(search))
                || (av.ReferenceValue != null && av.ReferenceValue.AttributeValues
                    .Any(rav => rav.StringValue != null && rav.StringValue.ToLower().Contains(search)))
            );
        }

        // Counting scans every matching value rather than a window of them, so it is skipped entirely when the
        // caller already holds the total. Ordering cannot change how many values match.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await Matching(Repository.Database.Set<MetaverseObjectAttributeValue>().Where(av => av.MetaverseObject.Id == metaverseObjectId)).CountAsync();

        var values = await Matching(Repository.Database.MetaverseObjectValuesOf(metaverseObjectId))
            .AsNoTracking()
            // The id is the whole sort key, so it is already the total order Skip/Take windows need; there is no
            // second key that could tie.
            .OrderBy(av => av.Id)
            .Skip(offset)
            .Take(count)
            .Include(av => av.Attribute)
            .ToListAsync();
        await AttachReferencedMetaverseObjectsAsync(values);

        return (values, totalCount);
    }

    /// <summary>
    /// Sets the referenced object on every value that references one, read by id with its Object Type and no values:
    /// a referenced object is named from <see cref="MetaverseObject.CachedDisplayName"/>, which
    /// <see cref="MetaverseObject.Name"/> falls back to. Never an Include from the values themselves: the planner
    /// cannot tell that a large group's few non-member values reference few objects, so it drove that read from every
    /// Display Name value in the metaverse and a group of 594,000 members took 18 seconds to open.
    /// </summary>
    private async Task AttachReferencedMetaverseObjectsAsync(IReadOnlyCollection<MetaverseObjectAttributeValue> values)
    {
        var referencedIds = values
            .Where(v => v.ReferenceValueId.HasValue)
            .Select(v => v.ReferenceValueId!.Value)
            .Distinct()
            .ToList();
        if (referencedIds.Count == 0)
            return;

        var referencedObjects = await Repository.Database.MetaverseObjects
            .AsNoTracking()
            .Include(mo => mo.Type)
            .Where(mo => referencedIds.Contains(mo.Id))
            .ToDictionaryAsync(mo => mo.Id);

        foreach (var value in values.Where(v => v.ReferenceValueId.HasValue))
            value.ReferenceValue = referencedObjects.GetValueOrDefault(value.ReferenceValueId!.Value);
    }

    public async Task<List<Guid>> GetMetaverseObjectIdsByDateAttributeRangeAsync(int metaverseObjectTypeId, int attributeId, DateTime? afterUtc, DateTime throughUtc)
    {
        // Superset candidate selection for the outbound (export) lane of the Temporal Scope Reconciler (#892).
        // The composite (AttributeId, DateTimeValue) partial index serves the equality-then-range predicate;
        // "DateTimeValue" IS NOT NULL also excludes asserted-null marker rows. Filtering by object type is
        // required because a Metaverse Attribute is shared across types. The final in/out-of-scope decision is
        // the reconciler's in-memory full evaluation, so a generous window here is safe.
        var sql = @"SELECT DISTINCT av.""MetaverseObjectId"" AS ""Value""
                    FROM ""MetaverseObjectAttributeValues"" av
                    INNER JOIN ""MetaverseObjects"" mvo ON mvo.""Id"" = av.""MetaverseObjectId""
                    WHERE av.""AttributeId"" = {0}
                      AND mvo.""TypeId"" = {1}
                      AND av.""DateTimeValue"" IS NOT NULL
                      AND av.""DateTimeValue"" <= {2}";
        var parameters = new List<object> { attributeId, metaverseObjectTypeId, throughUtc };
        if (afterUtc.HasValue)
        {
            sql += @"
                      AND av.""DateTimeValue"" > {3}";
            parameters.Add(afterUtc.Value);
        }

        return await Repository.Database.Database
            .SqlQueryRaw<Guid>(sql, parameters.ToArray())
            .ToListAsync();
    }

    #endregion

}
