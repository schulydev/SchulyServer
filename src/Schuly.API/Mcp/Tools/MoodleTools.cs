using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Schuly.Domain.Mcp;
using static Schuly.API.Mcp.Tools.McpToolSupport;

namespace Schuly.API.Mcp.Tools
{
    /// <summary>Moodle courses, course contents, assignments and deadlines through the Moodle plugin's endpoints, called in process with the caller's principal.</summary>
    [McpServerToolType]
    public sealed class MoodleTools(InProcessPluginApi plugins)
    {
        private const string Base = "/api/plugins/moodle/accounts";
        private const string AccountHelp = "Moodle account from list_school_accounts (moodleAccounts); defaults to the first one.";

        [McpServerTool(Name = "list_moodle_courses", Title = "List Moodle courses", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
        [Description("Lists the courses the student is enrolled in on Moodle, with progress and last access. Use a course id with get_moodle_course_contents.")]
        [McpAccess(McpArea.Documents, McpAccessLevel.Read)]
        public async Task<string> ListCourses([Description(AccountHelp)] Guid? accountId = null, CancellationToken ct = default)
        {
            var account = await AccountAsync(accountId, ct);
            return Serialize(new { accountId = account, courses = Items(Ensure(await plugins.GetAsync($"{Base}/{account}/courses", ct))).Select(c => Clean(c)) });
        }

        [McpServerTool(Name = "get_moodle_course_contents", Title = "Get Moodle course contents", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
        [Description("Lists a Moodle course's sections with their activities and resources (assignments, quizzes, files, links, pages) as plain text, including file names.")]
        [McpAccess(McpArea.Documents, McpAccessLevel.Read)]
        public async Task<string> GetCourseContents([Description("Course id from list_moodle_courses.")] long courseId, [Description(AccountHelp)] Guid? accountId = null, CancellationToken ct = default)
        {
            if (courseId <= 0)
                throw new McpException("Pass a course id from list_moodle_courses.");
            var account = await AccountAsync(accountId, ct);
            return Serialize(new { accountId = account, courseId, sections = Items(Ensure(await plugins.GetAsync($"{Base}/{account}/courses/{courseId}/contents", ct))).Select(s => Clean(s)) });
        }

        [McpServerTool(Name = "list_moodle_assignments", Title = "List Moodle assignments", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
        [Description("Lists Moodle assignments with their due and cut-off dates and the task description, soonest first. Optionally for one course.")]
        [McpAccess(McpArea.Calendar, McpAccessLevel.Read)]
        public async Task<string> ListAssignments([Description("Only this course (id from list_moodle_courses).")] long? courseId = null, [Description(AccountHelp)] Guid? accountId = null, CancellationToken ct = default)
        {
            var account = await AccountAsync(accountId, ct);
            var path = courseId is > 0 ? $"{Base}/{account}/assignments?courseId={courseId}" : $"{Base}/{account}/assignments";
            return Serialize(new { accountId = account, assignments = Items(Ensure(await plugins.GetAsync(path, ct))).Select(a => Clean(a)) });
        }

        [McpServerTool(Name = "list_moodle_deadlines", Title = "List Moodle deadlines", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
        [Description("Lists what Moodle says the student still has to do: assignments due, quizzes closing and other open activities, with overdue ones flagged.")]
        [McpAccess(McpArea.Calendar, McpAccessLevel.Read)]
        public async Task<string> ListDeadlines([Description(AccountHelp)] Guid? accountId = null, CancellationToken ct = default)
        {
            var account = await AccountAsync(accountId, ct);
            return Serialize(new { accountId = account, deadlines = Items(Ensure(await plugins.GetAsync($"{Base}/{account}/deadlines", ct))).Select(d => Clean(d)) });
        }

        private async Task<Guid> AccountAsync(Guid? requested, CancellationToken ct)
        {
            var accounts = Items(Ensure(await plugins.GetAsync(Base, ct))).Select(a => Guid.TryParse(Str(a, "id"), out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
            if (requested is { } wanted)
                return accounts.Contains(wanted) ? wanted : throw new McpException("That Moodle account is not connected to Schuly.");
            return accounts.Count > 0 ? accounts[0] : throw new McpException("No Moodle account is connected to Schuly. Connect one in the Schuly app first.");
        }

        private static JsonElement? Ensure(PluginApiResponse response)
        {
            if (response.IsSuccess)
                return response.Json();
            var message = response.Json() is { } error ? Str(error, "message") : null;
            throw new McpException(response.StatusCode switch
            {
                StatusCodes.Status404NotFound => "Not found. Either the account or course does not exist or the Moodle plugin is not installed on this Schuly server.",
                StatusCodes.Status409Conflict => message ?? "The Moodle sign-in has expired. Sign in again in the Schuly app.",
                _ => message ?? "Moodle did not answer. Try again later.",
            });
        }
    }
}
