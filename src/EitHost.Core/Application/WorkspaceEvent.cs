namespace EitHost.Core.Application;

public abstract record WorkspaceEvent(
    Guid CorrelationId,
    DateTimeOffset OccurredAt,
    string SourceModule);

