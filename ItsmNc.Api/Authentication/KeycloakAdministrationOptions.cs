namespace ItsmNc.Api.Authentication;

public sealed class KeycloakAdministrationOptions
{
    internal const string Section = "KeycloakAdministration";
    internal const string HttpClientName = "KeycloakAdministration";

    public bool Enabled { get; set; }
    public string ServiceClientId { get; set; } = string.Empty;
    public string ServiceClientSecret { get; set; } = string.Empty;
    public Guid ApplicationClientUuid { get; set; }
}
