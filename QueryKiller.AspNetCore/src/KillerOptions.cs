public class KillerOptions
{
    public int PollIntervalSeconds { get; set; } = 5;
    public bool DryRun { get; set; } = false;
    public string[] KillableStatementPrefixes { get; set; } = ["SELECT", "WITH"];
    public Dictionary<string, int> UserTimeouts { get; set; } = new();
}
