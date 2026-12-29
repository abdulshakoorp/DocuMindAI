# Hosting DocuMind in IIS

This guide puts DocuMind on a Windows server at `https://documindai.example.com`, with SQL Server 2025 and import from
OneDrive. Replace that address with yours everywhere. Run the commands in **PowerShell as administrator** on the server.

The commands use these names. Set them first, and again whenever you open a new window:

```powershell
$HostName = "documindai.example.com"; $Site = "DocuMind"; $App = "C:\inetpub\DocuMind"; $Data = "D:\DocuMindData"
```

## 1. Install the prerequisites

IIS with WebSockets (used by every interactive page) and Application Initialization (starts the app without a visitor):

```powershell
Install-WindowsFeature Web-Server, Web-WebSockets, Web-AppInit -IncludeManagementTools
```

On Windows 10 or 11, select the same items under **Turn Windows features on or off**.

Then install the **.NET 10 Hosting Bundle** from <https://dotnet.microsoft.com/download/dotnet/10.0>, after IIS, and restart IIS:

```powershell
iisreset
```

The server must be able to reach the internet directly over HTTPS: DocuMind does not use a proxy for cloud storage and
links, because a proxy would bypass its address checks.

## 2. Publish the app

On the development machine, then copy the folder's content to `C:\inetpub\DocuMind` on the server:

```powershell
dotnet publish src/DocuMind.Web -c Release -o publish/DocuMind
```

## 3. Create the data folder

It holds the uploaded files, the encryption keys and the logs. Keep it outside the site folder, so that publishing never
touches it and IIS never serves it.

```powershell
New-Item -ItemType Directory -Force $App, $Data
```

## 4. Create the application pool

```powershell
Import-Module WebAdministration
New-WebAppPool $Site
Set-ItemProperty "IIS:\AppPools\$Site" managedRuntimeVersion ""
Set-ItemProperty "IIS:\AppPools\$Site" startMode AlwaysRunning
Set-ItemProperty "IIS:\AppPools\$Site" processModel.idleTimeout ([TimeSpan]::Zero)
Set-ItemProperty "IIS:\AppPools\$Site" processModel.loadUserProfile $true
Set-ItemProperty "IIS:\AppPools\$Site" recycling.disallowOverlappingRotation $true
```

| Setting | Why |
|---|---|
| Always running, no idle time-out | Documents are processed inside the site. If IIS puts it to sleep, processing stops until the next visitor. |
| Load user profile | Windows needs it to protect the encryption keys. |
| No overlapping recycle, and one worker process (the default) | Only one copy of the app should renew cloud storage sign-ins. |

Give the pool's account access to the two folders:

```powershell
icacls $App /grant "IIS AppPool\${Site}:(OI)(CI)RX"
icacls $Data /inheritance:r /grant "Administrators:(OI)(CI)F" "SYSTEM:(OI)(CI)F" "IIS AppPool\${Site}:(OI)(CI)M"
```

## 5. Create the site with HTTPS

HTTPS is required: Microsoft, Google and Dropbox send users back only to HTTPS addresses (except `localhost`).
Import a certificate for the host name into **Local Computer → Personal**, find its thumbprint, and create the site:

```powershell
Get-ChildItem Cert:\LocalMachine\My | Format-Table Subject, NotAfter, Thumbprint
```

```powershell
New-Website -Name $Site -PhysicalPath $App -ApplicationPool $Site -HostHeader $HostName -Port 80
New-WebBinding -Name $Site -Protocol https -Port 443 -HostHeader $HostName -SslFlags 1
(Get-WebBinding -Name $Site -Protocol https).AddSslCertificate("<thumbprint>", "My")
Set-ItemProperty "IIS:\Sites\$Site" applicationDefaults.preloadEnabled $true
```

The site answers with an error until step 7 is done. DocuMind sends visitors from HTTP to HTTPS by itself.

**Keep secrets out of the IIS log.** By default IIS records the part of each address after the `?`. For DocuMind that
includes password reset links and sign-in codes. In IIS Manager select the site, then **Logging → Select Fields**, clear
**URI Query (cs-uri-query)** and select **Apply**.

## 6. Give the site access to SQL Server

Run this in SQL Server Management Studio. When SQL Server runs on another machine, use the web server's account
`DOMAIN\SERVERNAME$` in place of `IIS APPPOOL\DocuMind`.

```sql
CREATE DATABASE DocuMind;
ALTER DATABASE DocuMind SET READ_COMMITTED_SNAPSHOT ON;
CREATE LOGIN [IIS APPPOOL\DocuMind] FROM WINDOWS;
GO
USE DocuMind;
CREATE USER [IIS APPPOOL\DocuMind] FOR LOGIN [IIS APPPOOL\DocuMind];
ALTER ROLE db_owner ADD MEMBER [IIS APPPOOL\DocuMind];
```

DocuMind creates and updates its tables when it starts, which is why it needs `db_owner` on this one database.

## 7. Enter the settings

Settings go into the application pool's environment variables. **Not into `web.config`**, which is public in the
repository and overwritten by every publish. User secrets from the development machine do not apply on the server.

In IIS Manager select the **server**, then **Configuration Editor**, and choose the section
`system.applicationHost/applicationPools`. Open the collection, select **DocuMind**, open **environmentVariables**, add
the entries below and select **Apply**.

| Name | Value |
|---|---|
| `Database__Provider` | `SqlServer` |
| `Database__ConnectionString` | `Server=localhost;Database=DocuMind;Integrated Security=true;TrustServerCertificate=true` (use `localhost\<instance>` for a named instance) |
| `Storage__RootPath` | `D:\DocuMindData` |
| `AllowedHosts` | `documindai.example.com` |
| `ASPNETCORE_HTTPS_PORT` | `443` |
| `CloudStorage__PublicUrl` | `https://documindai.example.com` |
| `Email__PublicUrl` | `https://documindai.example.com` |
| `CloudStorage__OneDrive__ClientId` | From step 8 |
| `CloudStorage__OneDrive__ClientSecret` | From step 8 |

Enter the last two together: with only one of them the app does not start. Until you have both, leave them out.

Windows keeps these values in `applicationHost.config`, which only administrators can read. After every change:

```powershell
Restart-WebAppPool $Site
```

**Password reset messages** are saved in `D:\DocuMindData\outbox` until you configure a mail server; see
[Forgotten passwords](../README.md#forgotten-passwords).

## 8. Register DocuMind with Microsoft, once

This is done by one person, once. The users never see it: they press **Connect** and sign in with their own account.
Microsoft lists an Azure account with an active subscription as a prerequisite for registering an app.

1. Open <https://entra.microsoft.com> and go to **App registrations → New registration**.
2. For the account types, choose the option for **any organizational directory and personal Microsoft accounts**.
3. Under **Redirect URI** choose **Web** and enter exactly:

   ```text
   https://documindai.example.com/cloud-storage/onedrive/callback
   ```

4. Select **Register** and copy the **Application (client) ID**.
5. Under **API permissions**, add the *delegated* Microsoft Graph permissions `Files.Read`, `User.Read` and `offline_access`.
6. Under **Certificates & secrets**, create a client secret and copy its **Value**. Note when it expires: from that day on
   nobody can connect or import until you enter a new one in step 7.

Enter the ID and the secret in step 7 and restart the pool. Some companies let only an administrator approve new apps.
Their staff see a message about this when they connect, and need that approval first.

Google Drive and Dropbox work the same way, with `/cloud-storage/googledrive/callback` and
`/cloud-storage/dropbox/callback`; see [Cloud storage](../README.md#cloud-storage).

## 9. Check that it works

1. Open `https://documindai.example.com/health/ready`. It shows `Healthy`.
2. Create your account and sign in, then add an AI provider under **Settings**.
3. **Settings → Cloud storage → Connect** at OneDrive, and sign in.
4. Open a knowledge base and import one file with **Import from cloud**, then ask a question about it.
5. Once all accounts exist, add `Auth__AllowRegistration` = `false` in step 7, so that strangers cannot register.

## Moving from a development machine

Start with an empty database on the server. API keys and cloud storage connections cannot be copied, because Windows ties
the encryption keys to the account that created them: enter the API keys and connect again on the server.

## Updating

Stop the pool, copy the newly published files over the old ones, start it again:

```powershell
Stop-WebAppPool $Site
```

```powershell
Start-WebAppPool $Site
```

Back up `D:\DocuMindData` and the database **together** first. Do not change the pool's account later: the encryption
keys could no longer be read, and every user would have to enter API keys and connect cloud storage again. To be
independent of the account, configure a certificate with `KeyProtection__CertificatePath`.

## Problems

| What you see | Likely cause |
|---|---|
| HTTP 500.19 | The Hosting Bundle is missing, or was installed before IIS. Install or repair it and run `iisreset`. |
| HTTP 500.30 | The app stopped at start-up. The reason is in **Event Viewer → Windows Logs → Application** and usually in `D:\DocuMindData\logs`. Often the connection string, database access, or half of a client ID and secret pair. |
| HTTP 400 "Invalid Hostname" | `AllowedHosts` does not match the address in the browser. |
| Upload fails with 413 | The file is above the limit. `Uploads__MaxFileSizeMb` and `maxAllowedContentLength` in `web.config` must be raised together. |
| Microsoft shows `AADSTS50011` | The redirect URI differs from the one registered. Compare `CloudStorage__PublicUrl` with step 8, letter by letter. |
| Pages load, but nothing reacts | WebSockets or long requests are blocked by a proxy or firewall in front of IIS. |
| Documents stay in the queue | The pool is sleeping or stopped. Check step 4 and *Preload Enabled* in step 5. |
