namespace Schuly.Domain
{
    public class Grade : Base, ISyncedEntity
    {
        public string? Source { get; set; }
        public string? ExternalId { get; set; }

        /// <summary>The school classes of the grade's course, comma-separated, when the plugin knows them (e.g. BW23a).</summary>
        public string? ClassNames { get; set; }

        public decimal Score { get; set; }
        public decimal Weighting { get; set; }

        public Guid ExamId { get; set; }
        public Exam? Exam { get; set; }
        public Guid SchoolUserId { get; set; }
        public SchoolUser? SchoolUser { get; set; }
    }
}
