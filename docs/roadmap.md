# Roadmap

Planned work, in no fixed order. Nothing on this page is available yet.

## More ways to sign in

[Single sign-on](operations/single-sign-on.md) works with Microsoft Entra ID, Keycloak and authentik today. The same groups,
roles, second factor and rechecks are planned for **LDAP**, with Active Directory and OpenLDAP. The directory password is
entered in Acre and checked over TLS. Groups are searched in the directory.

## Mail through Exchange Online

Sending with Microsoft Graph as an alternative to SMTP, with an app registration of its own that is limited to one mailbox.
