using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace Itsum.UiPreview
{
    /// <summary>
    /// Slow in-memory stand-in for Dataverse: answers exactly the requests the save logic sends,
    /// with a delay per call so the test can interact with the tool while a save is running.
    /// </summary>
    internal sealed class FakeOrganizationService : IOrganizationService
    {
        private readonly int _delayMs;
        private readonly string[] _tables;
        private readonly Entity[] _solutions;

        /// <param name="delayMs">Delay per call.</param>
        /// <param name="extraTables">Additional generated tables (real environments have hundreds) with 40 columns each.</param>
        /// <param name="solutions">Number of solutions (the first tenth unmanaged) – real environments have hundreds.</param>
        public FakeOrganizationService(int delayMs, int extraTables = 0, int solutions = 0)
        {
            _delayMs = delayMs;
            _tables = Tables.Concat(Enumerable.Range(0, extraTables).Select(i => $"contoso_table{i:000}")).ToArray();
            _solutions = Enumerable.Range(0, solutions).Select(i =>
            {
                var s = new Entity("solution", Guid.NewGuid());
                s["uniquename"] = $"Solution{i:000}";
                s["friendlyname"] = $"Solution {i:000}";
                s["ismanaged"] = i >= solutions / 10;
                s["version"] = $"1.0.{i}.0";
                return s;
            }).ToArray();
        }

        public ConcurrentQueue<string> Calls { get; } = new ConcurrentQueue<string>();

        /// <summary>Tables asked for per metadata query ("*" = all tables).</summary>
        public ConcurrentQueue<string> MetadataQueries { get; } = new ConcurrentQueue<string>();

        /// <summary>Tables that exist in every fake environment.</summary>
        public static readonly string[] Tables = { "account", "contact", "contoso_project", "salesorder", "systemuser" };

        /// <summary>All tables of this fake environment.</summary>
        public string[] AllTables => _tables;

        /// <summary>The solutions of this fake environment.</summary>
        public Entity[] SolutionRecords => _solutions;

        private static EntityMetadata Table(string name)
        {
            var display = char.ToUpperInvariant(name[0]) + name.Substring(1);
            // generated tables: every second one also has a German name (the others show “!” with German selected)
            var german = name.StartsWith("contoso_table") && int.Parse(name.Substring("contoso_table".Length)) % 2 == 0;
            var english = new LocalizedLabel(display, 1033);
            var meta = new EntityMetadata
            {
                LogicalName = name,
                IsAuditEnabled = new BooleanManagedProperty(name == "account"),
                DisplayName = german ? new Label(english, new[] { english, new LocalizedLabel(display + " (DE)", 1031) }) : new Label(display, 1033)
            };
            var name1 = new StringAttributeMetadata { LogicalName = "name", DisplayName = new Label("Name", 1033), IsAuditEnabled = new BooleanManagedProperty(true) };
            var name2 = new StringAttributeMetadata { LogicalName = "description", DisplayName = new Label("Description", 1033), IsAuditEnabled = new BooleanManagedProperty(false) };
            var columns = new List<AttributeMetadata> { name1, name2 };
            if (name.StartsWith("contoso_table"))
                columns.AddRange(Enumerable.Range(0, 38).Select(i => new StringAttributeMetadata
                {
                    LogicalName = $"contoso_field{i:00}",
                    DisplayName = new Label($"Field {i:00}", 1033),
                    IsAuditEnabled = new BooleanManagedProperty(i % 3 == 0)
                }));
            typeof(EntityMetadata).GetProperty("Attributes").GetSetMethod(true).Invoke(meta, new object[] { columns.ToArray() });
            return meta;
        }

        public OrganizationResponse Execute(OrganizationRequest request)
        {
            Thread.Sleep(request is PublishXmlRequest ? _delayMs * 3 : _delayMs);
            Calls.Enqueue(request.RequestName);
            switch (request)
            {
                case RetrieveMetadataChangesRequest r:
                    var names = (r.Query.Criteria?.Conditions.AsEnumerable() ?? Enumerable.Empty<Microsoft.Xrm.Sdk.Metadata.Query.MetadataConditionExpression>())
                        .Where(x => x.PropertyName == "LogicalName")
                        .SelectMany(x => x.Value is string s ? new[] { s } : x.Value as string[] ?? new string[0])
                        .ToList();
                    MetadataQueries.Enqueue(names.Count == 0 ? "*" : string.Join(",", names));
                    var collection = new EntityMetadataCollection();
                    foreach (var table in names.Count == 0 ? _tables : _tables.Where(names.Contains)) collection.Add(Table(table));
                    var changes = new RetrieveMetadataChangesResponse();
                    changes.Results["EntityMetadata"] = collection;
                    return changes;
                case RetrieveEntityRequest r:
                    var entity = new RetrieveEntityResponse();
                    entity.Results["EntityMetadata"] = new EntityMetadata
                    {
                        LogicalName = r.LogicalName,
                        IsAuditEnabled = new BooleanManagedProperty(false),
                        DisplayName = new Label(),
                        DisplayCollectionName = new Label(),
                        Description = new Label()
                    };
                    return entity;
                case RetrieveAttributeRequest r:
                    var attribute = new RetrieveAttributeResponse();
                    attribute.Results["AttributeMetadata"] = new StringAttributeMetadata
                    {
                        LogicalName = r.LogicalName,
                        IsAuditEnabled = new BooleanManagedProperty(false),
                        DisplayName = new Label(),
                        Description = new Label()
                    };
                    return attribute;
                case PublishXmlRequest _:
                    return new PublishXmlResponse();
                default:
                    return new OrganizationResponse(); // Update*Request etc.
            }
        }

        public Guid Create(Entity entity) => throw new NotSupportedException();
        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) => throw new NotSupportedException();
        public void Update(Entity entity) => Calls.Enqueue("Update " + entity.LogicalName);
        public void Delete(string entityName, Guid id) => throw new NotSupportedException();
        public EntityCollection RetrieveMultiple(QueryBase query)
        {
            if (query is QueryExpression q && q.EntityName == "solution")
            {
                Thread.Sleep(_delayMs);
                return new EntityCollection(_solutions.OrderBy(s => s.GetAttributeValue<string>("friendlyname")).ToList());
            }
            return new EntityCollection();
        }
        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
    }
}
