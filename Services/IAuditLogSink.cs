namespace WhiteListApi.Services;

public interface IAuditLogSink
{
    bool TryEnqueue(AuditLogEntry entry);
}
