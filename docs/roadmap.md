# Roadmap

Planned work, in no fixed order. Nothing on this page is available yet.

## More ways to sign in

[Single sign-on](operations/single-sign-on.md) works with Microsoft Entra ID today. The same groups, roles, second factor and
rechecks are planned for:

- **Keycloak and authentik**, with OpenID Connect. Groups are entered by the name that the provider puts in its token.
- **LDAP**, for Active Directory and OpenLDAP. The directory password is entered in Acre and checked over TLS. Groups are
  searched in the directory.

These are for signing in only. They do not become sources for access reviews.

## Mail through Exchange Online

Sending with Microsoft Graph as an alternative to SMTP, with an app registration of its own that is limited to one mailbox.
