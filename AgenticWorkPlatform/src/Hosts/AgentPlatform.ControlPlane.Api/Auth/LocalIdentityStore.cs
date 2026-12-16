using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// One local account in the standalone identity store. Passwords are stored as
/// PBKDF2-SHA256 digests, never in plaintext; <see cref="PasswordHash"/> never leaves the store.
/// </summary>
public sealed record LocalUser(
    int Id,
    string Username,
    string DisplayName,
    string PasswordHash,
    bool Enabled,
    List<string> Groups,
    DateTimeOffset CreatedAt);

/// <summary>
/// A local group. <see cref="Roles"/> holds Windshift-style scope keys (e.g. <c>system.admin</c>)
/// and/or direct AWP role names; <see cref="LocalIdentityStore.RolesFor"/> expands both.
/// </summary>
public sealed record LocalGroup(string Name, List<string> Roles);

/// <summary>
/// File-backed local identity store (<c>&lt;Platform:DataDirectory&gt;/identity.json</c>) used when the
/// platform runs in <c>standalone</c> edition and must authenticate and authorize on its own, mimicking
/// the Windshift users/groups/scopes model. In <c>crewConnected</c> edition the store is idle: Windshift
/// is the authentication and authorization authority and this file holds nothing.
/// </summary>
public sealed class LocalIdentityStore
{
    /// <summary>AWP role names accepted directly in a group's role list.</summary>
    internal static readonly IReadOnlySet<string> KnownRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "WorkRequester", "ActionApprover", "PlanApprover", "DeliverableAcceptor",
        "Auditor", "ProjectManager", "AgentOperator", "AgentCatalogManager",
    };

    internal const string SystemAdminScope = "system.admin";
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private Payload? _payload;

    public LocalIdentityStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "identity.json");
        // Seed eagerly so the host can log the generated admin credential at startup and tests
        // can read it without first touching the store.
        Get();
    }

    /// <summary>
    /// Password chosen for the seeded <c>admin</c> account the first time the store is created, or null
    /// when the store already existed or the operator supplied <c>AWP_ADMIN_PASSWORD</c>. The host logs it
    /// once so a fresh deployment has a usable first credential; afterwards it is not recoverable.
    /// </summary>
    public string? SeedAdminPassword { get; private set; }

    internal Payload Get()
    {
        lock (_gate)
        {
            return _payload ??= Load();
        }
    }

    /// <summary>Verifies credentials; returns null for unknown users, disabled accounts, or a wrong password.</summary>
    public LocalUser? Authenticate(string username, string password)
    {
        var user = Get().Users.FirstOrDefault(u =>
            string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        if (user is null || !user.Enabled || !VerifyPassword(password, user.PasswordHash))
        {
            return null;
        }

        return user;
    }

    public bool VerifyPassword(string password, string hash) => VerifyPasswordCore(password, hash);

    /// <summary>Expands a user's group memberships into the effective AWP role set.</summary>
    public IReadOnlyList<string> RolesFor(LocalUser user)
    {
        var roles = new List<string>();
        foreach (var group in Get().Groups)
        {
            if (!user.Groups.Contains(group.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var key in group.Roles)
            {
                if (WindshiftIdentityResolver.DefaultRoleMap.TryGetValue(key, out var mapped))
                {
                    roles.AddRange(mapped);
                }
                else if (KnownRoles.Contains(key))
                {
                    roles.Add(key);
                }
            }
        }

        return roles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public List<LocalUser> ListUsers() => Get().Users.OrderBy(u => u.Id).ToList();

    public List<LocalGroup> ListGroups() => Get().Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public LocalUser CreateUser(string username, string displayName, string password, IEnumerable<string> groups)
    {
        lock (_gate)
        {
            var payload = Get();
            if (payload.Users.Any(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"User '{username}' already exists.");
            }

            var user = new LocalUser(payload.NextUserId++, username, displayName, HashPassword(password), true,
                groups.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), DateTimeOffset.UtcNow);
            payload.Users.Add(user);
            Save(payload);
            return user;
        }
    }

    /// <summary>Applies a partial update; null fields keep their current value. Throws <see cref="ArgumentException"/> on unknown ids or duplicate renames.</summary>
    public LocalUser UpdateUser(int id, string? displayName, bool? enabled, List<string>? groups, string? newPassword)
    {
        lock (_gate)
        {
            var payload = Get();
            var user = payload.Users.FirstOrDefault(u => u.Id == id)
                ?? throw new ArgumentException($"User {id} was not found.");
            var updated = user with
            {
                DisplayName = displayName ?? user.DisplayName,
                Enabled = enabled ?? user.Enabled,
                Groups = groups is null ? user.Groups : groups.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                PasswordHash = newPassword is null ? user.PasswordHash : HashPassword(newPassword),
            };
            payload.Users[payload.Users.IndexOf(user)] = updated;
            Save(payload);
            return updated;
        }
    }

    /// <summary>Self-service password change: verifies the current password before replacing it.</summary>
    public void ChangePassword(string username, string currentPassword, string newPassword)
    {
        lock (_gate)
        {
            var payload = Get();
            var user = payload.Users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"User '{username}' was not found.");
            if (!VerifyPassword(currentPassword, user.PasswordHash))
            {
                throw new ArgumentException("The current password is incorrect.");
            }

            var updated = user with { PasswordHash = HashPassword(newPassword) };
            payload.Users[payload.Users.IndexOf(user)] = updated;
            Save(payload);
        }
    }

    public void DeleteUser(int id)
    {
        lock (_gate)
        {
            var payload = Get();
            var user = payload.Users.FirstOrDefault(u => u.Id == id)
                ?? throw new ArgumentException($"User {id} was not found.");
            payload.Users.Remove(user);
            Save(payload);
        }
    }

    public LocalGroup CreateGroup(string name, IEnumerable<string> roles)
    {
        lock (_gate)
        {
            var payload = Get();
            if (payload.Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"Group '{name}' already exists.");
            }

            var group = new LocalGroup(name, roles.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            payload.Groups.Add(group);
            Save(payload);
            return group;
        }
    }

    /// <summary>Replaces a group's role list; callers guard the last-system-admin invariant.</summary>
    public LocalGroup UpdateGroup(string name, List<string> roles)
    {
        lock (_gate)
        {
            var payload = Get();
            var group = payload.Groups.FirstOrDefault(g =>
                string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Group '{name}' was not found.");
            var updated = group with { Roles = roles.Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
            payload.Groups[payload.Groups.IndexOf(group)] = updated;
            Save(payload);
            return updated;
        }
    }

    public void DeleteGroup(string name)
    {
        lock (_gate)
        {
            var payload = Get();
            var group = payload.Groups.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Group '{name}' was not found.");
            payload.Groups.Remove(group);
            Save(payload);
        }
    }

    /// <summary>True when the user's groups grant the raw system-admin scope (before role expansion).</summary>
    public bool HasSystemAdmin(LocalUser user)
    {
        var payload = Get();
        return user.Groups.Any(g => payload.Groups.Any(gr =>
            string.Equals(gr.Name, g, StringComparison.OrdinalIgnoreCase) &&
            gr.Roles.Contains(SystemAdminScope, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>True when at least one enabled user keeps the system-admin scope after the named group is removed.</summary>
    internal bool KeepsSystemAdminAfterRemovingGroup(string groupName)
    {
        var payload = Get();
        return payload.Users.Any(u => u.Enabled && u.Groups.Any(g =>
            !string.Equals(g, groupName, StringComparison.OrdinalIgnoreCase) &&
            payload.Groups.Any(gr => string.Equals(gr.Name, g, StringComparison.OrdinalIgnoreCase) &&
                gr.Roles.Contains(SystemAdminScope, StringComparer.OrdinalIgnoreCase))));
    }

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return $"pbkdf2${Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    private static bool VerifyPasswordCore(string password, string hash)
    {
        var parts = hash.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2" || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private Payload Load()
    {
        if (File.Exists(_path))
        {
            try
            {
                if (JsonSerializer.Deserialize<Payload>(File.ReadAllText(_path), Json) is { } stored)
                {
                    return stored;
                }
            }
            catch (JsonException)
            {
                // Corrupt file: reseed rather than lock the operator out of their own platform.
            }
        }

        var payload = Seed();
        Save(payload);
        return payload;
    }

    private Payload Seed()
    {
        var fromEnv = Environment.GetEnvironmentVariable("AWP_ADMIN_PASSWORD");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return new Payload
            {
                NextUserId = 2,
                Users =
                [
                    new LocalUser(1, "admin", "Platform administrator", HashPassword(fromEnv), true, ["platform-admins"], DateTimeOffset.UtcNow),
                ],
                Groups =
                [
                    new LocalGroup("platform-admins", [SystemAdminScope]),
                    new LocalGroup("operators", ["ProjectManager", "AgentOperator", "AgentCatalogManager"]),
                ],
            };
        }

        var generated = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        SeedAdminPassword = generated;
        return new Payload
        {
            NextUserId = 2,
            Users =
            [
                new LocalUser(1, "admin", "Platform administrator", HashPassword(generated), true, ["platform-admins"], DateTimeOffset.UtcNow),
            ],
            Groups =
            [
                new LocalGroup("platform-admins", [SystemAdminScope]),
                new LocalGroup("operators", ["ProjectManager", "AgentOperator", "AgentCatalogManager"]),
            ],
        };
    }

    private void Save(Payload payload)
    {
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, Json));
        File.Move(temp, _path, overwrite: true);
    }

    internal sealed class Payload
    {
        public int NextUserId { get; set; } = 1;
        public List<LocalUser> Users { get; set; } = [];
        public List<LocalGroup> Groups { get; set; } = [];
    }
}