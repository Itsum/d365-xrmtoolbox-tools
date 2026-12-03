using System;
using System.Collections.Concurrent;
using System.Threading;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace D365Tools.UiPreview
{
    /// <summary>
    /// Slow in-memory stand-in for Dataverse: answers exactly the requests the save logic sends,
    /// with a delay per call so the test can interact with the tool while a save is running.
    /// </summary>
    internal sealed class FakeOrganizationService : IOrganizationService
    {
        private readonly int _delayMs;

        public FakeOrganizationService(int delayMs) { _delayMs = delayMs; }

        public ConcurrentQueue<string> Calls { get; } = new ConcurrentQueue<string>();

        public OrganizationResponse Execute(OrganizationRequest request)
        {
            Thread.Sleep(request is PublishXmlRequest ? _delayMs * 3 : _delayMs);
            Calls.Enqueue(request.RequestName);
            switch (request)
            {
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
        public EntityCollection RetrieveMultiple(QueryBase query) => new EntityCollection();
        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
    }
}
