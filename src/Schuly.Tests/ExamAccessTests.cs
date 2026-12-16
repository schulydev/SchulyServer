using Schuly.Application.Queries.Exam;
using Schuly.Domain;
using Schuly.Domain.Enums;
using Schuly.Tests.TestHelpers;

namespace Schuly.Tests
{
    public class ExamAccessTests
    {
        private static Guid Seed(string dbName)
        {
            var schoolId = Guid.NewGuid();
            var alice = TestDb.NewSchoolUser(schoolId, "Alice");
            var carol = TestDb.NewSchoolUser(schoolId, "Carol");
            var bob = TestDb.NewSchoolUser(schoolId, "Bob");

            var class1 = new Class { Name = "Class 1", SchoolId = schoolId, Students = { alice, carol } };
            var class2 = new Class { Name = "Class 2", SchoolId = schoolId, Students = { bob } };

            var exam1 = new Exam { Name = "Exam 1", Type = default, Class = class1 };
            exam1.Grades.Add(new Grade { Score = 5.0m, Weighting = 1, SchoolUserId = alice.Id });
            exam1.Grades.Add(new Grade { Score = 4.0m, Weighting = 1, SchoolUserId = carol.Id });

            var exam2 = new Exam { Name = "Exam 2", Type = default, Class = class2 };
            exam2.Grades.Add(new Grade { Score = 3.0m, Weighting = 1, SchoolUserId = bob.Id });

            var carolsOnly = new Exam { Name = "Carol's exam", Type = default, Class = class1 };
            carolsOnly.Grades.Add(new Grade { Score = 4.5m, Weighting = 1, SchoolUserId = carol.Id });

            var upcoming = new Exam { Name = "Upcoming", Type = default, Class = class1, ReportedTo = { alice } };
            var carolsUpcoming = new Exam { Name = "Carol's upcoming", Type = default, Class = class1, ReportedTo = { carol } };

            using var ctx = TestDb.NewContext(dbName);
            ctx.Classes.AddRange(class1, class2);
            ctx.Exams.AddRange(exam1, exam2, carolsOnly, upcoming, carolsUpcoming);
            ctx.SaveChanges();
            return alice.Id;
        }

        [Test]
        public async Task Student_only_sees_exams_for_their_enrolled_classes()
        {
            var aliceId = Seed(nameof(Student_only_sees_exams_for_their_enrolled_classes));
            using var ctx = TestDb.NewContext(nameof(Student_only_sees_exams_for_their_enrolled_classes));

            var handler = new GetExamsQueryHandler(ctx, new FakeUserService(aliceId));
            var result = await handler.Handle(new GetExamsQuery(), CancellationToken.None);

            await Assert.That(result.IsSuccess).IsTrue();
            await Assert.That(result.Value!.Select(e => e.Name).Order().ToList()).IsEquivalentTo(["Exam 1", "Upcoming"]);
        }

        [Test]
        public async Task Student_does_not_see_a_classmates_exam_by_id()
        {
            const string db = nameof(Student_does_not_see_a_classmates_exam_by_id);
            var aliceId = Seed(db);
            using var ctx = TestDb.NewContext(db);
            var carols = ctx.Exams.Single(e => e.Name == "Carol's exam");

            var result = await new GetExamQueryHandler(ctx, new FakeUserService(aliceId)).Handle(new GetExamQuery(carols.Id), CancellationToken.None);

            await Assert.That(result.IsSuccess).IsFalse();
        }

        [Test]
        public async Task Student_only_sees_their_own_grade_on_a_shared_exam()
        {
            var aliceId = Seed(nameof(Student_only_sees_their_own_grade_on_a_shared_exam));
            using var ctx = TestDb.NewContext(nameof(Student_only_sees_their_own_grade_on_a_shared_exam));

            var handler = new GetExamsQueryHandler(ctx, new FakeUserService(aliceId));
            var result = await handler.Handle(new GetExamsQuery(), CancellationToken.None);

            var exam = result.Value!.Single(e => e.Name == "Exam 1");
            await Assert.That(exam.Grades.Count).IsEqualTo(1);
        }

    }
}
