using System;
using System.ComponentModel.DataAnnotations.Schema;
using Abp.Domain.Entities;

namespace TOEICReading4.Exams
{
    [Table("ExamSessionStates")]
    public class ExamSessionState : Entity<long>
    {
        public int ExamId { get; set; }

        public long UserId { get; set; }

        public string AnswersJson { get; set; }

        public int TimeRemainingSeconds { get; set; }

        public DateTime LastUpdated { get; set; }

        [ForeignKey(nameof(ExamId))]
        public virtual Exam Exam { get; set; }
    }
}