using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schuly.API.ApiKeys;
using Schuly.API.Controllers;
using Schuly.API.Email;
using Schuly.Application.Queries.Mcp;
using Schuly.Domain.Mcp;
using Schuly.Infrastructure;
using Schuly.Infrastructure.Mcp;
using Schuly.Infrastructure.Services;
using Schuly.Tests.Mcp;
using Schuly.Tests.TestHelpers;
using static Schuly.Tests.Mcp.McpTestSupport;

namespace Schuly.Tests.ApiKeys
{
    public class ApiKeyRestAccessTests
    {
        private static McpPermissionSet Only(params (McpArea Area, McpAccessLevel Level)[] areas) => new() { Areas = areas.ToDictionary(a => a.Area, a => a.Level), MicrosoftAccountIds = [] };

        [Test]
        public async Task A_key_works_on_an_allowed_endpoint_as_its_owner_with_no_roles()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(A_key_works_on_an_allowed_endpoint_as_its_owner_with_no_roles));
            var (userId, externalId) = await host.NewUserAsync();
            var (other, _) = await host.NewUserAsync();
            var (secret, _) = await host.NewKeyAsync(userId);

            var exams = await host.GetAsync("/api/Exams", secret);
            var who = await host.GetAsync("/api/test/whoami", secret);
            var principal = JsonDocument.Parse(await who.Content.ReadAsStringAsync()).RootElement;

            await Assert.That(exams.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(principal.GetProperty("sub").GetString()).IsEqualTo(externalId);
            await Assert.That(principal.GetProperty("auth").GetString()).IsEqualTo("api_key");
            await Assert.That(principal.GetProperty("roles").GetInt32()).IsEqualTo(0);
            await Assert.That(principal.GetProperty("scopes").EnumerateArray().Select(s => s.GetString())).Contains("schuly.grades.read");
        }

        [Test]
        public async Task A_key_is_refused_on_an_endpoint_without_the_access_attribute()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(A_key_is_refused_on_an_endpoint_without_the_access_attribute));
            var (userId, _) = await host.NewUserAsync();
            var (secret, _) = await host.NewKeyAsync(userId, McpPermissionSet.ReadOnly());

            foreach (var path in new[] { "/api/ping", "/api/Auth/me", "/api/notifications/preferences", "/api/linking/accounts", "/api/me/linked-accounts", "/api/plugins/anything", "/api/app", "/api/Auth/me/export" })
                await Assert.That((await host.GetAsync(path, secret)).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task A_key_without_the_scope_is_refused_and_scopes_are_read_live()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(A_key_without_the_scope_is_refused_and_scopes_are_read_live));
            var (userId, _) = await host.NewUserAsync();
            var (examsOnly, _) = await host.NewKeyAsync(userId, Only((McpArea.Exams, McpAccessLevel.Read)));
            var (readOnly, readOnlyId) = await host.NewKeyAsync(userId, McpPermissionSet.SchoolDataOnly());

            // Exams endpoints expose grades, so they need both areas.
            await Assert.That((await host.GetAsync("/api/Exams", examsOnly)).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
            await Assert.That((await host.GetAsync("/api/Agendas", examsOnly)).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
            await Assert.That((await host.GetAsync("/api/Exams", readOnly)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            // A read key cannot write.
            await Assert.That((await host.SendAsync(HttpMethod.Post, "/api/test/write", readOnly)).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

            await host.ScopedAsync(async sp => await sp.GetRequiredService<McpApiKeyService>().UpdatePermissionsAsync(userId, readOnlyId, Only((McpArea.Absences, McpAccessLevel.ReadWrite))));
            await Assert.That((await host.SendAsync(HttpMethod.Post, "/api/test/write", readOnly)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await host.GetAsync("/api/Exams", readOnly)).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task A_revoked_or_expired_or_unknown_key_is_unauthorized()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(A_revoked_or_expired_or_unknown_key_is_unauthorized));
            var (userId, _) = await host.NewUserAsync();
            var (revoked, revokedId) = await host.NewKeyAsync(userId);
            var (expired, expiredId) = await host.NewKeyAsync(userId);
            var (good, _) = await host.NewKeyAsync(userId);

            await host.ScopedAsync(async sp => await sp.GetRequiredService<McpApiKeyService>().RevokeAsync(userId, revokedId));
            await host.ScopedAsync(async sp =>
            {
                var db = sp.GetRequiredService<SchulyDbContext>();
                (await db.McpApiKeys.SingleAsync(k => k.Id == expiredId)).ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
                await db.SaveChangesAsync();
                return 0;
            });

            await Assert.That((await host.GetAsync("/api/Exams", revoked)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await host.GetAsync("/api/Exams", expired)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await host.GetAsync("/api/Exams", McpSecrets.ApiKeyPrefix + "guessed")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await host.GetAsync("/api/Exams", good)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        [Test]
        public async Task A_key_cannot_call_the_key_and_connection_management_endpoints()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(A_key_cannot_call_the_key_and_connection_management_endpoints));
            var (userId, externalId) = await host.NewUserAsync();
            var (secret, _) = await host.NewKeyAsync(userId, McpPermissionSet.ReadOnly());

            await Assert.That((await host.GetAsync("/api/mcp/keys", secret)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await host.SendAsync(HttpMethod.Post, "/api/mcp/keys", secret)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await host.GetAsync("/api/mcp/connections", secret)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

            // The sign-in session still manages them.
            await Assert.That((await host.GetAsync("/api/mcp/keys", McpHttpHost.WebToken(externalId))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        [Test]
        public async Task A_key_with_the_old_prefix_still_works()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(A_key_with_the_old_prefix_still_works));
            var (userId, _) = await host.NewUserAsync();
            var legacy = McpSecrets.LegacyApiKeyPrefix + "oldkeyoldkeyoldkeyoldkeyoldkeyoldkeyoldkey0";
            await host.ScopedAsync(async sp =>
            {
                var db = sp.GetRequiredService<SchulyDbContext>();
                db.McpApiKeys.Add(new McpApiKey { Id = Guid.NewGuid(), ApplicationUserId = userId, Name = "old", Prefix = legacy[..15], KeyHash = McpSecrets.Hash(legacy), Permissions = McpPermissionSet.SchoolDataOnly(), ExpiresAt = DateTime.UtcNow.AddDays(1) });
                await db.SaveChangesAsync();
                return 0;
            });
            var (fresh, _) = await host.NewKeyAsync(userId);

            await Assert.That(fresh).StartsWith("schuly_pat_");
            await Assert.That((await host.GetAsync("/api/Exams", legacy)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await host.GetAsync("/api/Exams", fresh)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        [Test]
        public async Task The_rate_limit_is_per_key()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(The_rate_limit_is_per_key), keyLimitPerMinute: 3);
            var (userId, externalId) = await host.NewUserAsync();
            var (first, _) = await host.NewKeyAsync(userId);
            var (second, _) = await host.NewKeyAsync(userId);

            for (var i = 0; i < 3; i++)
                await Assert.That((await host.GetAsync("/api/Exams", first)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await host.GetAsync("/api/Exams", first)).StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
            await Assert.That((await host.GetAsync("/api/Exams", second)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await host.GetAsync("/api/ping", McpHttpHost.WebToken(externalId))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        [Test]
        public async Task Activity_is_recorded_with_the_route_template_and_without_personal_data()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(Activity_is_recorded_with_the_route_template_and_without_personal_data));
            var (userId, _) = await host.NewUserAsync();
            var (secret, keyId) = await host.NewKeyAsync(userId);
            var examId = Guid.NewGuid();

            await host.GetAsync($"/api/Exams/search?examId={examId}&note=hunter2", secret);
            await host.GetAsync("/api/Auth/me", secret);

            var rows = await host.ScopedAsync(async sp => await sp.GetRequiredService<SchulyDbContext>().McpActivities.AsNoTracking().Where(a => a.McpApiKeyId == keyId).OrderBy(a => a.CreatedAt).ToListAsync());
            await Assert.That(rows.Count).IsEqualTo(2);
            var allowed = rows.Single(r => r.Allowed);
            await Assert.That(allowed.Surface).IsEqualTo(McpSurface.Rest);
            await Assert.That(allowed.Method).IsEqualTo("GET");
            await Assert.That(allowed.RoutePattern).IsEqualTo("api/Exams/search");
            await Assert.That(allowed.StatusCode).IsEqualTo(200);
            var denied = rows.Single(r => !r.Allowed);
            await Assert.That(denied.StatusCode).IsEqualTo(403);
            await Assert.That(denied.RoutePattern).IsEqualTo("api/Auth/me");
            var stored = string.Join('|', rows.SelectMany(r => new[] { r.ToolName, r.Method, r.RoutePattern }));
            await Assert.That(stored.Contains("hunter2") || stored.Contains(examId.ToString()) || stored.Contains(secret)).IsFalse();
        }

        [Test]
        public async Task The_sign_in_token_path_is_unchanged()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(The_sign_in_token_path_is_unchanged));
            var (_, externalId) = await host.NewUserAsync();
            var jwt = McpHttpHost.WebToken(externalId);

            await Assert.That(await (await host.GetAsync("/api/ping", jwt)).Content.ReadAsStringAsync()).IsEqualTo(externalId);
            await Assert.That((await host.GetAsync("/api/Exams", jwt)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await host.GetAsync("/api/Exams", null)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await host.GetAsync("/api/Exams", "not.a.jwt")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await host.GetAsync("/api/mcp/keys", jwt)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        [Test]
        public async Task The_public_document_lists_exactly_the_attributed_actions()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(The_public_document_lists_exactly_the_attributed_actions));
            var response = await host.GetAsync("/openapi/public.json", null);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

            var operations = doc.GetProperty("paths").EnumerateObject()
                .SelectMany(p => p.Value.EnumerateObject().Select(o => (Path: p.Name, Method: o.Name, Op: o.Value)))
                .Where(x => x.Path.StartsWith("/api/") && x.Path != "/api/test/whoami" && x.Path != "/api/test/write")
                .ToList();

            var attributed = typeof(ApiKeyAccessAttribute).Assembly.GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Where(m => m.GetCustomAttributes<ApiKeyAccessAttribute>().Any())
                .ToList();

            await Assert.That(operations.Count).IsEqualTo(attributed.Count);
            await Assert.That(operations.Count).IsGreaterThan(10);
            foreach (var (path, _, op) in operations)
            {
                await Assert.That(op.TryGetProperty("x-schuly-scope", out var scope) && scope.GetArrayLength() > 0).IsTrue();
                await Assert.That(op.GetProperty("security").EnumerateArray().Count()).IsEqualTo(1);
                await Assert.That(op.GetProperty("security")[0].EnumerateObject().Single().Name).IsEqualTo("ApiKey");
                await Assert.That(op.GetProperty("operationId").GetString()).IsNotEmpty();
                foreach (var forbidden in new[] { "/api/mcp", "/api/Auth", "/api/linking", "/api/notifications", "/api/plugins", "/api/me/", "/api/Helply", "/api/helply" })
                    await Assert.That(path.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase)).IsFalse();
            }
            await Assert.That(doc.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("ApiKey", out _)).IsTrue();
            await Assert.That(doc.GetProperty("info").GetProperty("title").GetString()).IsEqualTo("Schuly public API");

            var v1 = JsonDocument.Parse(await (await host.GetAsync("/openapi/v1.json", null)).Content.ReadAsStringAsync()).RootElement;
            await Assert.That(v1.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("ApiKey", out _)).IsTrue();
        }

        [Test]
        public async Task A_school_accounts_key_cannot_read_the_grades_absences_and_exams_nested_in_users_and_classes()
        {
            await using var host = await ApiKeyHttpHost.StartAsync(nameof(A_school_accounts_key_cannot_read_the_grades_absences_and_exams_nested_in_users_and_classes));
            var (userId, externalId) = await host.NewUserAsync();
            var (accountsOnly, _) = await host.NewKeyAsync(userId, Only((McpArea.SchoolAccounts, McpAccessLevel.Read)));
            var (usersScopes, _) = await host.NewKeyAsync(userId, Only((McpArea.SchoolAccounts, McpAccessLevel.Read), (McpArea.Grades, McpAccessLevel.Read), (McpArea.Absences, McpAccessLevel.Read)));
            var (everything, _) = await host.NewKeyAsync(userId, Only((McpArea.SchoolAccounts, McpAccessLevel.Read), (McpArea.Grades, McpAccessLevel.Read), (McpArea.Absences, McpAccessLevel.Read), (McpArea.Exams, McpAccessLevel.Read), (McpArea.Calendar, McpAccessLevel.Read)));
            var id = Guid.NewGuid();
            var users = new[] { "/api/SchoolUsers", $"/api/SchoolUsers/{id}" };
            var classes = new[] { "/api/Class", $"/api/Class/search?classId={id}" };

            foreach (var path in users.Concat(classes))
                await Assert.That((await host.GetAsync(path, accountsOnly)).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
            foreach (var path in users)
                await Assert.That((await host.GetAsync(path, usersScopes)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            // Classes also embed the agenda and exams.
            foreach (var path in classes)
            {
                await Assert.That((await host.GetAsync(path, usersScopes)).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                await Assert.That((await host.GetAsync(path, everything)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            }
            // The sign-in session is unaffected.
            foreach (var path in users.Concat(classes))
                await Assert.That((await host.GetAsync(path, McpHttpHost.WebToken(externalId))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        // Which area each DTO's own data belongs to. A DTO type reached from an attributed action that is missing here fails the test below, so a new DTO or
        // a new nested property has to be given an area (and the action the matching [ApiKeyAccess]) before it can be exposed to keys.
        private static readonly Dictionary<Type, McpArea[]> DtoAreas = new()
        {
            [typeof(Schuly.Application.Dtos.AbsenceDto)] = [McpArea.Absences],
            [typeof(Schuly.Application.Dtos.GradeDto)] = [McpArea.Grades],
            [typeof(Schuly.Application.Dtos.ExamDto)] = [McpArea.Exams],
            [typeof(Schuly.Application.Dtos.AgendaEntryDto)] = [McpArea.Calendar],
            [typeof(Schuly.Application.Dtos.StudentDocumentDto)] = [McpArea.Documents],
            [typeof(Schuly.Application.Dtos.SemesterReportDto)] = [McpArea.Grades, McpArea.Absences],
            [typeof(Schuly.Application.Dtos.SemesterSubjectGradeDto)] = [McpArea.Grades],
            [typeof(Schuly.Application.Dtos.SchoolUserDto)] = [McpArea.SchoolAccounts],
            [typeof(Schuly.Application.Dtos.UserClassDto)] = [McpArea.SchoolAccounts],
            [typeof(Schuly.Application.Dtos.ClassDto)] = [McpArea.SchoolAccounts],
            [typeof(Schuly.Application.Dtos.ClassMemberDto)] = [McpArea.SchoolAccounts],
            [typeof(Schuly.Application.Dtos.TeacherDto)] = [McpArea.SchoolAccounts],
            [typeof(Schuly.Application.Dtos.SchoolDto)] = [McpArea.SchoolAccounts],
            [typeof(Schuly.Application.Dtos.MySchoolDto)] = [McpArea.SchoolAccounts],
        };

        private static Type Unwrap(Type type)
        {
            if (type.IsArray) return Unwrap(type.GetElementType()!);
            if (type.IsGenericType) return Unwrap(type.GetGenericArguments()[^1]);
            return Nullable.GetUnderlyingType(type) ?? type;
        }

        private static void Walk(Type type, HashSet<Type> seen)
        {
            type = Unwrap(type);
            if (type.Namespace != "Schuly.Application.Dtos" || !seen.Add(type)) return;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                Walk(property.PropertyType, seen);
        }

        [Test]
        public async Task Every_attributed_action_requires_the_area_of_each_dto_in_its_response()
        {
            var actions = typeof(ApiKeyAccessAttribute).Assembly.GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => (Type: t, Method: m)))
                .Where(x => x.Method.GetCustomAttributes<ApiKeyAccessAttribute>().Any())
                .ToList();
            var checkedActions = 0;

            foreach (var (type, method) in actions)
            {
                var reached = new HashSet<Type>();
                foreach (var produces in method.GetCustomAttributes<ProducesResponseTypeAttribute>().Where(p => p.StatusCode is >= 200 and < 300))
                    Walk(produces.Type, reached);
                if (reached.Count == 0) continue;
                checkedActions++;

                var unmapped = reached.Where(t => !DtoAreas.ContainsKey(t)).Select(t => t.Name).ToList();
                await Assert.That(unmapped).IsEmpty();

                var granted = method.GetCustomAttributes<ApiKeyAccessAttribute>().Select(a => a.Area).ToHashSet();
                var missing = reached.SelectMany(t => DtoAreas[t]).Where(a => !granted.Contains(a)).Distinct().Select(a => a.ToString()).ToList();
                await Assert.That(missing).IsEmpty();
            }
            await Assert.That(checkedActions).IsGreaterThan(10);
        }

        [Test]
        public async Task Only_absence_writes_are_open_to_keys_and_nothing_destructive()
        {
            var attributed = typeof(ApiKeyAccessAttribute).Assembly.GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => (Type: t, Method: m)))
                .Where(x => x.Method.GetCustomAttributes<ApiKeyAccessAttribute>().Any())
                .ToList();

            foreach (var (type, method) in attributed)
            {
                var verbs = method.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().SelectMany(a => a.HttpMethods).ToList();
                var writes = verbs.Any(v => v is "POST" or "PUT" or "PATCH");
                await Assert.That(verbs.Contains("DELETE")).IsFalse();
                if (writes)
                {
                    await Assert.That(type).IsEqualTo(typeof(AbsencesController));
                    await Assert.That(method.GetCustomAttributes<ApiKeyAccessAttribute>().All(a => a.Level == McpAccessLevel.ReadWrite && a.Area == McpArea.Absences)).IsTrue();
                }
            }
            await Task.CompletedTask;
        }

        [Test]
        public async Task The_management_api_names_the_surfaces_and_scopes_of_a_key()
        {
            using var db = TestDb.NewContext(nameof(The_management_api_names_the_surfaces_and_scopes_of_a_key));
            var (_, keys, _) = Services(db);
            var (user, _) = NewUser(db);
            var (created, _) = await keys.CreateAsync(user.Id, "script", Only((McpArea.Grades, McpAccessLevel.Read)), null);

            var dto = McpRedirects.ToDto(created!.Key);

            await Assert.That(dto.Surfaces).IsEquivalentTo(["rest", "mcp"]);
            await Assert.That(dto.Scopes).IsEquivalentTo(["schuly.grades.read"]);
            await Assert.That(created.Secret).StartsWith("schuly_pat_");
        }

        private sealed class RecordingNotifier : IApiKeyCreatedNotifier
        {
            public List<(string Email, string Name, DateTime? Expires)> Sent { get; } = [];

            public Task SendAsync(string email, string keyName, DateTime? expiresAt, CancellationToken cancellationToken)
            {
                Sent.Add((email, keyName, expiresAt));
                return Task.CompletedTask;
            }
        }

        [Test]
        public async Task Creating_a_key_mails_the_owner_without_the_key_and_a_failing_mail_does_not_block_it()
        {
            using var db = TestDb.NewContext(nameof(Creating_a_key_mails_the_owner_without_the_key_and_a_failing_mail_does_not_block_it));
            var (oauth, _, time) = Services(db);
            var (user, _) = NewUser(db);
            var notifier = new RecordingNotifier();
            var keys = new McpApiKeyService(db, oauth, Microsoft.Extensions.Options.Options.Create(new McpOAuthOptions()), time, notifier);

            var (created, _) = await keys.CreateAsync(user.Id, "CI script", null, null);

            await Assert.That(notifier.Sent.Count).IsEqualTo(1);
            await Assert.That(notifier.Sent[0].Email).IsEqualTo(user.Email);
            await Assert.That(notifier.Sent[0].Name).IsEqualTo("CI script");

            var message = SmtpApiKeyCreatedNotifier.Build(new Toamaisutaa.Email.Smtp.ToamaisutaaSmtpEmailOptions { From = "no-reply@schuly.test" }, user.Email!, "CI script", null);
            await Assert.That(message.HtmlBody + message.TextBody).DoesNotContain(created!.Secret);

            var failing = new McpApiKeyService(db, oauth, Microsoft.Extensions.Options.Options.Create(new McpOAuthOptions()), time, new ThrowingNotifier());
            await Assert.That((await failing.CreateAsync(user.Id, "second", null, null)).Key).IsNotNull();
        }

        private sealed class ThrowingNotifier : IApiKeyCreatedNotifier
        {
            public Task SendAsync(string email, string keyName, DateTime? expiresAt, CancellationToken cancellationToken) => throw new InvalidOperationException("smtp down");
        }
    }
}
