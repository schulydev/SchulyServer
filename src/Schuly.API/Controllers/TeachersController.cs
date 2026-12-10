using Mediator;
using Schuly.API.ApiKeys;
using Schuly.Domain.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Schuly.Application.Dtos;
using Schuly.Application.Queries.Teacher;

namespace Schuly.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class TeachersController(IMediator mediator) : ControllerBase
    {
        [HttpGet("{id:guid}")]
        [ApiKeyAccess(McpArea.SchoolAccounts, McpAccessLevel.Read)]
        [ProducesResponseType(typeof(TeacherDto), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetTeacher(Guid id, CancellationToken cancellationToken)
        {
            var result = await mediator.Send(new GetTeacherQuery(id), cancellationToken);
            return result.ToActionResult();
        }

        [HttpGet]
        [ApiKeyAccess(McpArea.SchoolAccounts, McpAccessLevel.Read)]
        [ProducesResponseType(typeof(List<TeacherDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetTeachers(CancellationToken cancellationToken)
        {
            var result = await mediator.Send(new GetTeachersQuery(), cancellationToken);
            return result.ToActionResult();
        }
    }
}
