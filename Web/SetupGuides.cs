using Acre.Data;

namespace Acre.Web;

/// <summary>One step of a setup guide. Title and text are resource keys; the command is shown as written.</summary>
public sealed record GuideStep(string Key, string? Shell = null, string? Command = null)
{
    public string Title => $"guide.{Key}.title";
    public string Text => $"guide.{Key}.text";
}

/// <summary>
/// How to create the least-privileged account each directory type needs. The commands match what the connectors read:
/// AD DS binds with a plain domain user over LDAPS or StartTLS; Entra uses an application with four read-only Graph permissions.
/// </summary>
public static class SetupGuides
{
    public static readonly IReadOnlyList<GuideStep> AdDs =
    [
        new("ad-account", "PowerShell", """
            Import-Module ActiveDirectory
            $domain = Get-ADDomain
            $password = Read-Host "Password for acre-reader" -AsSecureString
            New-ADUser -Name "acre-reader" -SamAccountName "acre-reader" `
              -UserPrincipalName "acre-reader@$($domain.DNSRoot)" `
              -Path $domain.UsersContainer `
              -Description "Acre: read-only directory access" `
              -AccountPassword $password -Enabled $true `
              -CannotChangePassword $true -PasswordNeverExpires $true
            """),
        new("ad-restrict", "PowerShell", """
            Set-ADAccountControl -Identity "acre-reader" -AccountNotDelegated $true
            Get-ADPrincipalGroupMembership -Identity "acre-reader" | Select-Object Name
            """),
        new("ad-values", "PowerShell", """
            $domain = Get-ADDomain
            "Search base:   $($domain.DistinguishedName)"
            "Bind identity: acre-reader@$($domain.DNSRoot)"
            Get-ADDomainController -Filter * | Select-Object HostName, IsGlobalCatalog
            """),
        new("ad-tls", "Bash", """
            DC=dc01.corp.example.com
            openssl s_client -connect "$DC:636" -servername "$DC" -verify_return_error </dev/null 2>&1 | grep -E "subject=|Verify return code"
            ldapsearch -H "ldaps://$DC" -D "acre-reader@corp.example.com" -W \
              -b "DC=corp,DC=example,DC=com" -s base "(objectClass=domain)" objectSid
            """),
        new("ad-acre")
    ];

    public static readonly IReadOnlyList<GuideStep> Entra =
    [
        new("entra-signin", "Bash", """
            az login --tenant contoso.onmicrosoft.com --allow-no-subscriptions
            TENANT_ID=$(az account show --query tenantId -o tsv)
            """),
        new("entra-app", "Bash", """
            APP_ID=$(az ad app create --display-name "Acre Access Reviews" \
              --sign-in-audience AzureADMyOrg --query appId -o tsv)
            az ad sp create --id "$APP_ID" > /dev/null
            """),
        new("entra-permissions", "Bash", """
            GRAPH=00000003-0000-0000-c000-000000000000
            for permission in GroupMember.Read.All User.Read.All Member.Read.Hidden Application.Read.All; do
              role=$(az ad sp show --id "$GRAPH" --query "appRoles[?value=='$permission'].id | [0]" -o tsv)
              az ad app permission add --id "$APP_ID" --api "$GRAPH" --api-permissions "$role=Role"
            done
            az ad app permission admin-consent --id "$APP_ID"
            """),
        new("entra-signins", "Bash", """
            role=$(az ad sp show --id "$GRAPH" --query "appRoles[?value=='AuditLog.Read.All'].id | [0]" -o tsv)
            az ad app permission add --id "$APP_ID" --api "$GRAPH" --api-permissions "$role=Role"
            az ad app permission admin-consent --id "$APP_ID"
            """),
        new("entra-certificate", "Bash", """
            openssl req -x509 -newkey rsa:3072 -sha256 -days 730 -nodes \
              -subj "/CN=Acre Graph" -keyout graph.key -out graph.crt
            openssl pkcs12 -export -inkey graph.key -in graph.crt -out graph-corporate.pfx
            az ad app credential reset --id "$APP_ID" --cert @graph.crt --append
            rm graph.key
            """),
        new("entra-install", "Bash", """
            install -m 0600 graph-corporate.pfx "$ACRE_INPUT/graph-corporate.pfx"
            docker restart -t 120 acre
            """),
        new("entra-acre", "Bash", """
            echo "Tenant ID:        $TENANT_ID"
            echo "Client ID:        $APP_ID"
            echo "Certificate path: /run/acre/secrets/graph-corporate.pfx"
            """)
    ];

    public static readonly IReadOnlyList<GuideStep> Abacus =
    [
        new("abacus-user"),
        new("abacus-rights"),
        new("abacus-check", "Bash", """
            ABACUS=https://abacus.example.org
            read -r -p "Client ID: " CLIENT_ID; read -r -s -p "Client secret: " CLIENT_SECRET; echo
            TOKEN_URL=$(curl -s "$ABACUS/.well-known/openid-configuration" | jq -r .token_endpoint)
            TOKEN=$(curl -s -u "$CLIENT_ID:$CLIENT_SECRET" -d grant_type=client_credentials "$TOKEN_URL" | jq -r .access_token)
            curl -s -H "Authorization: Bearer $TOKEN" "$ABACUS/api/provisioning-users/v1/roles?page_size=1" | jq .
            """),
        new("abacus-acre")
    ];

    public static readonly IReadOnlyList<GuideStep> Delinea =
    [
        new("delinea-account"),
        new("delinea-role"),
        new("delinea-folders"),
        new("delinea-check", "Bash", """
            SS=https://vault.example.org/SecretServer
            read -r -s -p "Password of acre-reader: " PASSWORD; echo
            TOKEN=$(curl -s -d grant_type=password --data-urlencode username=acre-reader \
              --data-urlencode "password=$PASSWORD" "$SS/oauth2/token" | jq -r .access_token)
            curl -s -H "Authorization: Bearer $TOKEN" "$SS/api/v1/version" | jq .
            curl -s -H "Authorization: Bearer $TOKEN" "$SS/api/v1/folders?take=5" | jq '.records[].folderPath'
            """),
        new("delinea-acre")
    ];

    public static readonly IReadOnlyList<GuideStep> DVelop =
    [
        new("dvelop-user"),
        new("dvelop-key"),
        new("dvelop-check", "Bash", """
            DV=https://dms.example.org
            read -r -s -p "API key of acre-reader: " KEY; echo
            curl -s -H "Authorization: Bearer $KEY" -H "Accept: application/json" "$DV/identityprovider/validate" | jq '{userName, displayName}'
            curl -s -H "Authorization: Bearer $KEY" -H "Accept: application/json" \
              "$DV/identityprovider/scim/groups?startIndex=1&count=5" | jq '.totalResults, [(.resources // .Resources)[].displayName]'
            """),
        new("dvelop-acre")
    ];

    public static IReadOnlyList<GuideStep> For(DirectoryKind kind) => kind switch
    {
        DirectoryKind.Entra => Entra,
        DirectoryKind.Abacus => Abacus,
        DirectoryKind.Delinea => Delinea,
        DirectoryKind.DVelop => DVelop,
        _ => AdDs
    };

    /// <summary>The prefix of a guide's resource keys and element IDs.</summary>
    public static string Prefix(DirectoryKind kind) => kind switch
    {
        DirectoryKind.Entra => "entra",
        DirectoryKind.Abacus => "abacus",
        DirectoryKind.Delinea => "delinea",
        DirectoryKind.DVelop => "dvelop",
        _ => "ad"
    };
}
