using System.Collections.Immutable;

namespace Mofta7.Policies;

/// <summary>Metadata from the trusted host. Never put prompts, arguments or secrets in these fields.</summary>
public sealed class AccessRequest
{
    public AccessRequest(string application, string operationId, string action, IEnumerable<string> capabilities,
        string? purpose = null, string? revision = null, string? initiator = null)
    {
        Application = Metadata.Required(application);
        OperationId = Metadata.Required(operationId);
        Action = Metadata.Required(action);
        Purpose = purpose == null ? action : Metadata.Required(purpose);
        Revision = revision == null ? null : Metadata.Required(revision);
        Initiator = initiator == null ? null : Metadata.Required(initiator);
        Capabilities = [.. capabilities.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (Capabilities.IsEmpty || Capabilities.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 256 ||
            c.Any(char.IsControl) || c.Contains('*')))
            throw new ArgumentException("Specify exact, nonempty capabilities.", nameof(capabilities));
    }

    public string Application { get; }
    public string OperationId { get; }
    public string Action { get; }
    public string Purpose { get; }
    public string? Revision { get; }
    public string? Initiator { get; }
    public ImmutableArray<string> Capabilities { get; }
}

/// <summary>Immutable review and audit envelope. RequestId is unique per attempt; OperationId is host-defined correlation.</summary>
public sealed record AccessContext(Guid RequestId, string Application, string OperationId, string Action, string Purpose,
    string? Revision, string? Initiator, ImmutableArray<string> Capabilities, string Binding, string Resource,
    string Endpoint, ImmutableArray<string> Scopes, Account? Account)
{
    public static AccessContext Create(AccessRequest request, TokenSource source, Account? account = null) =>
        new(Guid.NewGuid(), request.Application, request.OperationId, request.Action, request.Purpose,
            request.Revision, request.Initiator, request.Capabilities, source.Binding, source.Target.Name,
            source.Target.Endpoint.AbsoluteUri, source.Target.Scopes, account);
}
