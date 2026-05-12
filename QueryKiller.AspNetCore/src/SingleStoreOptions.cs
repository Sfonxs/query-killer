public class SingleStoreOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 3306;
    public string User { get; set; } = "root";
    public string Password { get; set; } = string.Empty;
    public string Database { get; set; } = string.Empty;
    public string SslMode { get; set; } = "Preferred";
    public int ConnectTimeoutSeconds { get; set; } = 10;
    public int CommandTimeoutSeconds { get; set; } = 10;
    public bool AllowPublicKeyRetrieval { get; set; } = false;
}
