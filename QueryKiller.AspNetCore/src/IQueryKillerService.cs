public interface IQueryKillerService
{
    Task RunOnceAsync(CancellationToken cancellationToken);
}
