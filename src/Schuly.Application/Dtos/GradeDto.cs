namespace Schuly.Application.Dtos
{
    public class GradeDto
    {
        public Guid Id { get; set; }
        public decimal Score { get; set; }
        public decimal Weighting { get; set; }
        public Guid ExamId { get; set; }
        public Guid SchoolUserId { get; set; }

        /// <summary>The school classes of the grade's course (e.g. BW23a), when the school says; empty otherwise.</summary>
        public List<string> ClassNames { get; set; } = [];
    }
}
