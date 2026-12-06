using AgentWeb.Shared.Workspace;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Modifica e cancellazione degli account da parte di un amministratore: /api/admin/users e Impostazioni → Utenti (in-process).
// Regole: nessuno cancella sé stesso o si toglie da solo il ruolo, e resta sempre almeno un amministratore.
// L'email (UserName) non si cambia: è la chiave testuale di messaggi, membri dei canali, cursori e sessioni.
// Errori: ArgumentException (input o regola violata, 400) e KeyNotFoundException (utente inesistente, 404).
public sealed class UserAdmin(AppDb db, UserManager<AppUser> users, RoleManager<IdentityRole> roles, SessionStore sessions, ChannelCache channels, ILogger<UserAdmin> log)
{
    // Advisory lock di transazione: due amministratori che si declassano o cancellano a vicenda nello stesso istante
    // non possono lasciare l'installazione senza amministratori (anche con più repliche).
    const long AdminLock = 0x4167576241646D6E; // "AgWbAdmn"
    public const int MaxDisplayName = 60;      // come il profilo (AppUser.DisplayName, HasMaxLength(60))

    // Al massimo UserLimits.MaxHumanUsers righe: niente paginazione.
    public async Task<List<UserAdminDto>> ListAsync(string caller, CancellationToken ct = default)
    {
        var admins = (await users.GetUsersInRoleAsync(AccountEndpoints.AdminRole)).Select(u => u.Id).ToHashSet();
        var me = users.NormalizeName(caller);
        var all = await users.Users.AsNoTracking().OrderBy(u => u.UserName)
            .Select(u => new { u.Id, u.UserName, u.NormalizedUserName, u.DisplayName }).ToListAsync(ct);
        return all.Select(u => new UserAdminDto(u.UserName!, u.DisplayName, admins.Contains(u.Id), u.NormalizedUserName == me)).ToList();
    }

    public async Task UpdateAsync(string caller, string? callerSid, string userName, UpdateUserRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var displayName = request.DisplayName?.Trim();
        if (displayName?.Length > MaxDisplayName) throw new ArgumentException(T("profile.nameLength"));
        var password = string.IsNullOrEmpty(request.NewPassword) ? null : request.NewPassword;

        AppUser user;
        bool self, wasAdmin;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            try
            {
                await LockAsync(ct);
                user = await FindAsync(userName);
                self = IsSelf(user, caller);
                wasAdmin = await users.IsInRoleAsync(user, AccountEndpoints.AdminRole);
                if (wasAdmin && !request.IsAdmin)
                {
                    if (self) throw new ArgumentException(T("users.cantDemoteSelf"));
                    if (await AdminCountAsync() <= 1) throw new ArgumentException(T("users.lastAdmin"));
                }
                // Prima tutte le verifiche, poi le scritture: una password debole non deve lasciare l'account senza password.
                if (password is not null)
                    foreach (var v in users.PasswordValidators) Check(await v.ValidateAsync(users, user, password));

                user.DisplayName = string.IsNullOrEmpty(displayName) ? null : displayName;
                Check(await users.UpdateAsync(user));
                if (password is not null)
                {
                    if (await users.HasPasswordAsync(user)) Check(await users.RemovePasswordAsync(user));
                    Check(await users.AddPasswordAsync(user, password));
                }
                if (request.IsAdmin && !wasAdmin)
                {
                    if (!await roles.RoleExistsAsync(AccountEndpoints.AdminRole)) Check(await roles.CreateAsync(new IdentityRole(AccountEndpoints.AdminRole)));
                    Check(await users.AddToRoleAsync(user, AccountEndpoints.AdminRole));
                }
                else if (!request.IsAdmin && wasAdmin) Check(await users.RemoveFromRoleAsync(user, AccountEndpoints.AdminRole));
                await tx.CommitAsync(ct);
            }
            catch
            {
                db.ChangeTracker.Clear(); // il contesto è di scope (un circuito Blazor dura a lungo): niente modifiche annullate rimaste in memoria
                throw;
            }
        }

        // Ruoli nei cookie e nei token: valgono dal prossimo login. Con la password cambiata, fuori anche chi la conosceva.
        var roleChanged = request.IsAdmin != wasAdmin;
        if (roleChanged || password is not null)
            await sessions.RevokeAllAsync(user.UserName!, except: self ? callerSid : null);
        log.LogInformation("Account {UserId} modificato da un amministratore (ruolo cambiato: {RoleChanged}, nuova password: {PasswordReset})",
            user.Id, roleChanged, password is not null);
    }

    // I messaggi, le reazioni e i canali creati restano (storico delle conversazioni); spariscono le appartenenze,
    // i cursori di lettura, le preferenze di notifica e i dispositivi push. Le sessioni e i token API vengono revocati.
    public async Task DeleteAsync(string caller, string userName, CancellationToken ct = default)
    {
        string name, id;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            try
            {
                await LockAsync(ct);
                var user = await FindAsync(userName);
                if (IsSelf(user, caller)) throw new ArgumentException(T("users.cantDeleteSelf"));
                if (await users.IsInRoleAsync(user, AccountEndpoints.AdminRole) && await AdminCountAsync() <= 1)
                    throw new ArgumentException(T("users.lastAdmin"));

                name = user.UserName!;
                id = user.Id;
                await db.ChannelMembers.Where(m => m.UserName == name).ExecuteDeleteAsync(ct);
                await db.ReadCursors.Where(r => r.UserName == name).ExecuteDeleteAsync(ct);
                await db.ThreadReadCursors.Where(r => r.UserName == name).ExecuteDeleteAsync(ct);
                await db.ChannelNotify.Where(n => n.UserName == name).ExecuteDeleteAsync(ct);
                await db.PushDevices.Where(d => d.UserName == name).ExecuteDeleteAsync(ct);
                Check(await users.DeleteAsync(user));
                await tx.CommitAsync(ct);
                channels.InvalidateAllChannels(); // non è più membro di nessun canale privato
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }

        await sessions.RevokeAllAsync(name); // chiude subito HTTP e realtime, token MCP/CLI compresi
        log.LogInformation("Account {UserId} cancellato da un amministratore", id);
    }

    Task LockAsync(CancellationToken ct) => db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({AdminLock})", ct);

    async Task<AppUser> FindAsync(string userName) =>
        await users.FindByNameAsync(userName?.Trim() ?? "") ?? throw new KeyNotFoundException(T("users.notFound"));

    bool IsSelf(AppUser user, string caller) => user.NormalizedUserName == users.NormalizeName(caller);

    async Task<int> AdminCountAsync() => (await users.GetUsersInRoleAsync(AccountEndpoints.AdminRole)).Count;

    static void Check(IdentityResult r)
    {
        if (!r.Succeeded) throw new ArgumentException(string.Join(" ", r.Errors.Select(e => e.Description)));
    }
}
