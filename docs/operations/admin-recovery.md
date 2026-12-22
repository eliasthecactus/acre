# Administrator recovery

If another administrator can still sign in, no recovery is needed: they choose **Reset access** under
[Settings → Users](administrators.md).

Use this when the administrator password, the authenticator and all recovery codes are lost, or to rotate the
administrator credentials. It requires shell access to the Docker host.

```sh
docker exec --user app -it \
  -e 'ConnectionStrings__Acre=Host=/run/acre/postgres;Port=5432;Database=acre;Username=acre_app;SSL Mode=Disable' \
  -e 'Acre__DataProtectionPath=/var/lib/acre/keys' \
  acre dotnet /opt/acre/Acre.dll --recover-admin
```

1. Enter the administrator email and a new password twice when prompted. The password is not echoed; never pass it as
   an argument or environment variable.
2. The command revokes all administrator sessions and recovery codes and resets the authenticator.
3. Sign in with the new password. Two-factor sign-in is off now: add an authenticator again under **Your account** and
   store the new recovery codes.

Notes:

- The command uses the language of the operator's terminal (`LANG`), falling back to English.
- It works for local administrators only, not for people who use [single sign-on](single-sign-on.md). Maintainers get a new link from an administrator.
- It does not reopen setup.
- Docker access grants full control of the deployment. Restrict it to trusted operators.

## Lost authenticator only

If you still have the password and an unused recovery code, no recovery is needed: choose the recovery code option at
the second-factor prompt. Each code works once. Create new codes under **Your
account** when you run low. To move to a new authenticator device, remove two-factor sign-in there with a recovery code
and add it again.
