# Sign-in

People can sign in to Vorrat with a local account, with an account from a directory (Active Directory or another LDAP server) and through OpenID Connect (Microsoft Entra ID, Keycloak and others). Several services can be active at the same time. Other programs use an API client with a key of its own, see [Foundation API](api-foundation.md#10-api-clients--apiclientsmanage).

Everything here is under **Users → Sign-in services** and needs the permission *Set up sign-in services* (`users.authentication`).

## How accounts work

- **A sign-in service proves who somebody is. Vorrat decides what they may do.** Rights come from roles and groups here, never directly from the provider.
- With *Create accounts at the first sign-in* everybody the service lets in gets an account. Without it, only people who already have one can sign in. Limit who gets in with the filter for accounts (LDAP) or by assigning users to the application (Entra ID).
- An account belongs to exactly one service and is recognised by an ID that never changes, not by its name. If somebody is renamed there, the account here follows. If another account already has the user name, the sign-in is refused (`security.accountConflict`); nothing is merged automatically.
- *Roles for everyone from this service* are given once, when the account is created.
- **Linked groups:** link a group of the directory to a group in Vorrat. Its members get the roles of that group. Membership is corrected at every sign-in and every synchronisation, in both directions. Groups that are not linked are ignored.
- Passwords of other services are never stored. The password of the service account and the client secret are encrypted with the master key and never shown again.

### Emergency access

A local account with the administrator role always remains. The last one can neither be deleted, locked nor lose the role; accounts of sign-in services do not count. Keep its password in a safe place. If it is lost, `vorrat admin reset-password` on the server sets a new one, see [Installation](installation.md).

New services are switched off. Test them first, then turn them on.

## Roles and permissions

What somebody may do comes from roles, given directly or through a group; several roles add up. Four roles are supplied:

| Role | Permissions |
|---|---|
| **Administrator** | everything, always |
| **Approver** | *See updates* (`updates.view`), *Approve updates* (`updates.approve`), *Decline updates* (`updates.decline`), *See computers* (`computers.view`), *See reports* (`reports.view`), *Export packages* (`transfer.export`) |
| **Caretaker** | *See updates* (`updates.view`), *See computers* (`computers.view`), *Manage computers* (`computers.manage`), *See reports* (`reports.view`) |
| **Viewer** | *See updates* (`updates.view`), *See computers* (`computers.view`), *See reports* (`reports.view`) |

Everything else belongs to administrators until you create a role for it under **Users → Roles**, for example a role for backups with *Backups* (`operations.backup`) and *See server information* (`operations.system`), or one for whoever carries the packages into the plant network with *Import packages* (`transfer.import`). Nobody can give away permissions he does not have himself.

## Active Directory

You need

- the name of at least one domain controller, as it appears in its certificate, for example `dc1.company.example`
- an ordinary domain account for the server. It needs no special rights, *Domain Users* is enough. A password that does not expire avoids surprises.
- a certificate on the domain controllers for LDAPS. A domain with its own certificate authority (AD CS) usually has one already. If Vorrat does not run on a computer of the domain, export the certificate of the authority as *Base-64 encoded X.509*.

Step by step:

1. In **Users → Sign-in services** choose *New sign-in service* and *Active Directory*.
2. **Name on the sign-in page:** what people see, for example “Company account”.
3. **Servers:** one domain controller per entry. If the first one does not answer, the next takes over. Port only if it is unusual.
4. **Encryption:** *LDAPS (port 636)*, or *StartTLS (port 389)*. Without encryption only a directory on the same computer is allowed. Paste the certificate of your own authority under *Own certificate authority* if this server does not know it. The check of the certificate cannot be switched off.
5. **Search base:** for example `DC=company,DC=example`, or an organisational unit if only its accounts may get in.
6. **Service account:** `vorrat@company.example` or the distinguished name, and its password.
7. Press *Test* with the name of a person. Every step is shown: server and certificate, service account, account found, groups. With the password of the person the sign-in itself is tested as well. Nobody is signed in and no account is created.
8. Save. On the tab *Groups* search for groups of the directory and link them to groups here. The primary group and groups within groups count.
9. *Turn on*. The sign-in page now offers the service.

People sign in with `anna`, `COMPANY\anna` or `anna@company.example`.

**Only some people:** give a filter for accounts, for example only members of a group (`{user}` stands for the entered name, `1.2.840.113556.1.4.1941` includes groups within groups):

```
(&(objectCategory=person)(objectClass=user)(|(sAMAccountName={user})(userPrincipalName={user}))(memberOf:1.2.840.113556.1.4.1941:=CN=Updates,OU=Groups,DC=company,DC=example))
```

### Synchronisation

With a service account Vorrat compares the known accounts at the chosen interval: names, e-mail and linked groups are updated, accounts that are locked, expired or deleted in the directory are locked here and signed out. When the directory knows them again, they are unlocked. Accounts locked by an administrator stay locked. Nobody new is created; that happens at the first sign-in.

If a comparison would lock more than five accounts and more than half of all, or everybody, it stops with a notice (`security.syncImplausible`). Usually a filter, the search base or a right to read has changed. If the accounts are really gone, lock or delete them under *Users*.

### Without a service account

*Directly with the account of the person signing in* needs no password on the server, but the name pattern, for example `{user}@company.example`. There is no synchronisation then: a lock in the directory takes effect here only at the next sign-in. Existing sessions end after the times in the settings.

## Other LDAP directories

Choose *LDAP directory*. The steps are the same. Defaults, all changeable under *Attributes*:

| | Active Directory | Other |
|---|---|---|
| Accounts | `sAMAccountName` or `userPrincipalName` | `(&(objectClass=person)(uid={user}))` |
| Unchanging ID | `objectGUID` | `entryUUID` |
| User name | `sAMAccountName` | `uid` |
| Display name | `displayName` | `cn` |
| Groups | calculated by the server (`tokenGroups`) | entries with `member`, `uniqueMember` or `memberUid`, up to ten levels |
| ID of a group | `objectSid` | `entryUUID` |

OpenLDAP and 389 Directory Server provide `entryUUID`. For a server without it, name an attribute that never changes and is never reused.

## Microsoft Entra ID

Entra ID needs an address of Vorrat that begins with `https://`. Enter it first in **Administration → Settings**, field *Address*; without it, the address in the browser is used, and people who open the server by another name are refused by Entra.

**In Vorrat**

1. **Users → Sign-in services → New sign-in service → Microsoft Entra ID.** The page shows the callback address, for example `https://updates.company.example/api/v1/session/external/entra/callback`. Copy it. It contains the short ID, so decide on that first.

**In the Entra admin center** (entra.microsoft.com, role *Application Administrator* or higher)

2. **App registrations → New registration.** Name, for example “Vorrat”. *Accounts in this organizational directory only*. Redirect URI: platform **Web**, the copied callback address. *Register*.
3. From the overview copy *Application (client) ID* and *Directory (tenant) ID*.
4. **Certificates & secrets → New client secret.** Copy the **value** at once; it is shown only here. Note when it expires.
5. For groups choose one of two ways:
   - **App roles** (recommended, works with every licence for single users): *App roles → Create app role*, member type *Users/Groups*, value for example `update-admins`. Then *Enterprise applications → Vorrat → Users and groups* to assign people or, with Entra ID P1, groups. The value of the role is the ID to link in Vorrat.
   - **Groups:** *Token configuration → Add groups claim → Security groups*, or *Groups assigned to the application*. The object ID of the group is the ID to link. Someone in more than 200 groups gets only a reference instead of the list, and the sign-in is refused with `security.tooManyGroups`; *Groups assigned to the application* avoids that.
6. Recommended: *Enterprise applications → Vorrat → Properties → Assignment required = Yes*. Then only assigned people can sign in.
7. If *Also sign out at the provider* is to lead back to Vorrat: *Authentication → Add URI*, the address of Vorrat itself with a slash at the end, for example `https://updates.company.example/`.

**Back in Vorrat**

8. Enter tenant ID, client ID and secret, press *Test*, then save.
9. **Try sign-in** on the tab *Test* leads to Entra and back and shows what Entra reports about you: name, ID and groups. Your session stays as it is, and nothing is created.
10. Link groups on the tab *Groups* with the IDs from step 5, then *Turn on*.

Vorrat asks only for `openid profile email`; it does not use Microsoft Graph and needs no administrator consent beyond that. People are recognised by their object ID (`oid`).

When the secret expires, nobody can sign in through Entra any more. Create a new one in time and enter it under *Settings*; the old one can stay valid in the meantime.

## Other OpenID Connect providers

Choose *OpenID Connect* and register an application at the provider with the authorization code flow and the callback address shown. PKCE is always used; an application without a secret works if the provider allows it.

- **Address of the provider:** the part before `/.well-known/openid-configuration`, for Keycloak `https://login.company.example/realms/company`. HTTPS is required, except on the same computer.
- **Groups:** the claims `groups` and `roles` are read. Keycloak sends groups after adding a mapper *Group Membership* to the client; switch off *Full group path* or link the name with its slash.
- **Claims:** if name, e-mail or groups are missing in the ID token, switch on *Also query the UserInfo endpoint*. *Try sign-in* shows what arrives.
- Tokens have to be signed with a public key (RS, PS or ES). `none` and shared secrets are refused.

There is no synchronisation with OpenID Connect: groups and locks take effect at the next sign-in. If somebody leaves, lock the account here as well, or keep sessions short (**Settings → Sessions**).

## If it does not work

| Message | Cause |
|---|---|
| Certificate not trusted | The authority is missing under *Own certificate authority*, or the name under *Servers* is not the one in the certificate (an IP address usually is not). |
| Sign-in with the service account failed | Wrong password, expired or locked. For AD use `name@domain`. |
| Account not found | Search base or filter do not cover it. Two matches count as none. |
| Entra: *AADSTS50011* | The callback address there differs from the one shown, often `http` or another name. Set the address in the settings. |
| Entra: *AADSTS7000215* | The ID of the secret was entered instead of its value, or it has expired. |
| `security.externalSignInFailed` | More than ten minutes passed at the provider, cookies are blocked, or the clock of the server is wrong. |
| `security.noAccount` | Accounts are not created automatically and there is none yet. |
| `security.accountConflict` | A local account or one from another service has the same user name. Rename or delete one of them. |

Details are in the server log; every sign-in and every change is in the audit log.
