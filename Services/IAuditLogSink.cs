namespace WhiteListApi.Services;

public interface IAuditLogSink
{
    void Enqueue(AuditLogEntry entry);
}
