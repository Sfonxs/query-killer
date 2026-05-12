public record ProcessListEntry(
    long Id,
    string User,
    string Host,
    string? Db,
    string Command,
    long TimeSeconds,
    string? State,
    string? Info
);
