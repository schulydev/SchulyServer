using Mediator;
using Schuly.API.ApiKeys;
using Schuly.Domain.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Schuly.Application.Dtos;
using Schuly.Application.Queries.SemesterReport;

namespace Schuly.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class SemesterReportsController(IMediator mediator) : ControllerBase
    {
        [HttpGet]
        [ApiKeyAccess(McpArea.Grades, McpAccessLevel.Read)]
        [ApiKeyAccess(McpArea.Absences, McpAccessLevel.Read)]
        [ProducesResponseType(typeof(List<SemesterReportDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetSemesterReports(CancellationToken cancellationToken)
        {
            var result = await mediator.Send(new GetSemesterReportsQuery(), cancellationToken);
            return result.ToActionResult();
        }
    }
}
