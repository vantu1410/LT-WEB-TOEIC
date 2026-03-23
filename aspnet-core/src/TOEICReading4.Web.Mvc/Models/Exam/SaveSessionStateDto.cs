using System.Collections.Generic;

namespace TOEICReading4.Web.Models.Exam
{
    public class SaveSessionStateDto
    {
        public int ExamId { get; set; }

        public int TimeRemainingSeconds { get; set; }

        public Dictionary<int, string> Answers { get; set; }
    }
}