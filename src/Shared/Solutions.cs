using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata.Query;
using Microsoft.Xrm.Sdk.Query;

namespace Itsum.Shared
{
    internal sealed class SolutionInfo
    {
        public Guid Id;
        public string UniqueName;
        public string FriendlyName;
        public bool IsManaged;
        public string Version;

        public override string ToString() => $"{FriendlyName}  ({UniqueName}{(IsManaged ? ", managed" : "")})";
    }

    /// <summary>Solution component types used by the tools.</summary>
    internal static class ComponentType
    {
        public const int Entity = 1;
        public const int Attribute = 2;
        public const int OptionSet = 9;
        public const int Relationship = 10;
        public const int SystemForm = 60;
    }

    /// <summary>What a solution contains, resolved to the names/ids the tools work with.</summary>
    internal sealed class SolutionScope
    {
        public SolutionInfo Solution;

        /// <summary>Table logical name → true if the table is included with all subcomponents.</summary>
        public readonly Dictionary<string, bool> Entities = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>"table.column" of columns that are in the solution on their own.</summary>
        public readonly HashSet<string> Attributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Metadata/record ids of all components (tables, columns, choices, relationships, forms).</summary>
        public readonly HashSet<Guid> ComponentIds = new HashSet<Guid>();

        public IEnumerable<string> EntityNames => Entities.Keys;
        public bool ContainsEntity(string entity) => Entities.ContainsKey(entity);
        public bool AllOf(string entity) => Entities.TryGetValue(entity, out var all) && all;
        public bool ContainsAttribute(string entity, string attribute) => AllOf(entity) || Attributes.Contains(entity + "." + attribute);
        public bool ContainsComponent(string entity, Guid id) => AllOf(entity) || (id != Guid.Empty && ComponentIds.Contains(id));
    }

    internal static class Solutions
    {
        /// <summary>Visible solutions except the Default solution (which contains everything).</summary>
        public static List<SolutionInfo> Retrieve(IOrganizationService service)
        {
            var query = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "friendlyname", "ismanaged", "version") };
            query.Criteria.AddCondition("isvisible", ConditionOperator.Equal, true);
            query.Criteria.AddCondition("uniquename", ConditionOperator.NotEqual, "Default");
            query.AddOrder("friendlyname", OrderType.Ascending);
            return service.RetrieveMultiple(query).Entities
                .Select(s => new SolutionInfo
                {
                    Id = s.Id,
                    UniqueName = s.GetAttributeValue<string>("uniquename"),
                    FriendlyName = s.GetAttributeValue<string>("friendlyname"),
                    IsManaged = s.GetAttributeValue<bool>("ismanaged"),
                    Version = s.GetAttributeValue<string>("version")
                })
                .OrderBy(s => s.IsManaged)
                .ThenBy(s => s.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static SolutionScope ResolveScope(IOrganizationService service, SolutionInfo solution)
        {
            var scope = new SolutionScope { Solution = solution };
            var entityIds = new Dictionary<Guid, bool>();
            var attributeIds = new HashSet<Guid>();

            var query = new QueryExpression("solutioncomponent")
            {
                ColumnSet = new ColumnSet("componenttype", "objectid", "rootcomponentbehavior"),
                PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
            };
            query.Criteria.AddCondition("solutionid", ConditionOperator.Equal, solution.Id);
            query.Criteria.AddCondition("componenttype", ConditionOperator.In,
                ComponentType.Entity, ComponentType.Attribute, ComponentType.OptionSet, ComponentType.Relationship, ComponentType.SystemForm);

            while (true)
            {
                var page = service.RetrieveMultiple(query);
                foreach (var component in page.Entities)
                {
                    var type = component.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0;
                    var id = component.GetAttributeValue<Guid>("objectid");
                    scope.ComponentIds.Add(id);
                    if (type == ComponentType.Entity)
                        entityIds[id] = (component.GetAttributeValue<OptionSetValue>("rootcomponentbehavior")?.Value ?? 0) == 0;
                    else if (type == ComponentType.Attribute)
                        attributeIds.Add(id);
                }
                if (!page.MoreRecords) break;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }

            if (entityIds.Count > 0)
            {
                var entityQuery = new EntityQueryExpression
                {
                    Criteria = new MetadataFilterExpression(LogicalOperator.And),
                    Properties = new MetadataPropertiesExpression("LogicalName", "MetadataId")
                };
                entityQuery.Criteria.Conditions.Add(new MetadataConditionExpression("MetadataId", MetadataConditionOperator.In, entityIds.Keys.ToArray()));
                var response = (RetrieveMetadataChangesResponse)service.Execute(new RetrieveMetadataChangesRequest { Query = entityQuery });
                foreach (var em in response.EntityMetadata)
                    scope.Entities[em.LogicalName] = em.MetadataId.HasValue && entityIds.TryGetValue(em.MetadataId.Value, out var all) && all;
            }

            if (attributeIds.Count > 0)
            {
                // Fast: look only in the solution's own tables (a single column normally comes with its table as "shell").
                // Searching every table of the environment took a long time in large orgs – only done for leftovers.
                var unresolved = new HashSet<Guid>(attributeIds);
                if (scope.Entities.Count > 0) ResolveAttributes(service, scope, scope.Entities.Keys.ToArray(), unresolved);
                if (unresolved.Count > 0) ResolveAttributes(service, scope, null, unresolved);
            }
            return scope;
        }

        private static void ResolveAttributes(IOrganizationService service, SolutionScope scope, string[] tables, HashSet<Guid> unresolved)
        {
            var query = new EntityQueryExpression
            {
                Criteria = new MetadataFilterExpression(LogicalOperator.And),
                Properties = new MetadataPropertiesExpression("LogicalName", "Attributes"),
                AttributeQuery = new AttributeQueryExpression
                {
                    Criteria = new MetadataFilterExpression(LogicalOperator.And),
                    Properties = new MetadataPropertiesExpression("LogicalName", "MetadataId")
                }
            };
            if (tables != null) query.Criteria.Conditions.Add(new MetadataConditionExpression("LogicalName", MetadataConditionOperator.In, tables));
            query.AttributeQuery.Criteria.Conditions.Add(new MetadataConditionExpression("MetadataId", MetadataConditionOperator.In, unresolved.ToArray()));

            var response = (RetrieveMetadataChangesResponse)service.Execute(new RetrieveMetadataChangesRequest { Query = query });
            foreach (var em in response.EntityMetadata.Where(e => e.Attributes != null && e.Attributes.Length > 0))
            {
                if (!scope.Entities.ContainsKey(em.LogicalName)) scope.Entities[em.LogicalName] = false;
                foreach (var am in em.Attributes)
                {
                    scope.Attributes.Add(em.LogicalName + "." + am.LogicalName);
                    if (am.MetadataId.HasValue) unresolved.Remove(am.MetadataId.Value);
                }
            }
        }

        /// <summary>
        /// Adds a component to an unmanaged solution. Tables are added without subcomponents
        /// (only what was actually changed ends up in the solution).
        /// </summary>
        public static void AddComponent(IOrganizationService service, string solutionUniqueName, int componentType, Guid componentId)
        {
            if (componentId == Guid.Empty) return;
            service.Execute(new AddSolutionComponentRequest
            {
                ComponentType = componentType,
                ComponentId = componentId,
                SolutionUniqueName = solutionUniqueName,
                AddRequiredComponents = false,
                DoNotIncludeSubcomponents = componentType == ComponentType.Entity
            });
        }
    }
}
