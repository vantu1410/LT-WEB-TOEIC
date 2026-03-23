using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Abp;
using Abp.BackgroundJobs;
using Abp.Dependency;
using Abp.Domain.Repositories;
using Abp.Domain.Uow;
using Abp.Notifications;
using Abp.Threading;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using TOEICReading4.Exams;
using TOEICReading4.Web.Controllers;

namespace TOEICReading4.Web.Jobs
{
    [Serializable]
    public class ExamParseJobArgs
    {
        public string FilePath { get; set; }
        public string ExamTitle { get; set; }
        public int Duration { get; set; }
        public long? UserId { get; set; }
        public int? TenantId { get; set; }
    }

    public class ExamParseJob : BackgroundJob<ExamParseJobArgs>, ITransientDependency
    {
        private readonly IRepository<Exam, int> _examRepository;
        private readonly IRepository<Question, int> _questionRepository;
        private readonly IRepository<Passage, int> _passageRepository;
        private readonly INotificationPublisher _notificationPublisher;
        private readonly ExamParserService _parserService;

        public ExamParseJob(
            IRepository<Exam, int> examRepository,
            IRepository<Question, int> questionRepository,
            IRepository<Passage, int> passageRepository,
            INotificationPublisher notificationPublisher)
        {
            _examRepository = examRepository;
            _questionRepository = questionRepository;
            _passageRepository = passageRepository;
            _notificationPublisher = notificationPublisher;
            _parserService = new ExamParserService();
        }

        [UnitOfWork]
        public override void Execute(ExamParseJobArgs args)
        {
            try
            {
                string extractedText = ExtractTextFromDocx(args.FilePath);
                var parsedData = _parserService.ParseAndValidate(extractedText);

                var newExam = new Exam
                {
                    Title = args.ExamTitle,
                    DurationMinutes = args.Duration,
                    CreatedAt = DateTime.Now
                };

                int examId = _examRepository.InsertAndGetId(newExam);

                var passageIdMap = new Dictionary<int, int>();
                foreach (var passage in parsedData.Passages)
                {
                    int realId = _passageRepository.InsertAndGetId(new Passage { ExamId = examId, PartNumber = passage.PartNumber, Content = passage.Content });
                    passageIdMap[passage.TempId] = realId;
                }

                int totalQuestions = parsedData.Questions.Count;
                foreach (var question in parsedData.Questions)
                {
                    _questionRepository.Insert(new Question
                    {
                        ExamId = examId,
                        PartNumber = question.PartNumber,
                        QuestionNumber = question.QuestionNumber,
                        Content = question.Content,
                        OptionA = question.OptionA,
                        OptionB = question.OptionB,
                        OptionC = question.OptionC,
                        OptionD = question.OptionD,
                        CorrectKey = question.CorrectKey,
                        PassageId = question.PassageTempId.HasValue ? passageIdMap[question.PassageTempId.Value] : (int?)null
                    });
                }

                CurrentUnitOfWork.SaveChanges();

                // Bắn thông báo SignalR thành công
                if (args.UserId.HasValue)
                {
                    var userIdentifier = new UserIdentifier(args.TenantId, args.UserId.Value);
                    AsyncHelper.RunSync(() => _notificationPublisher.PublishAsync(
                        "App.ExamParsedSuccess",
                        new MessageNotificationData($"Đề thi {args.ExamTitle} đã được lưu thành công {totalQuestions}/{totalQuestions} câu!"),
                        severity: NotificationSeverity.Success,
                        userIds: new[] { userIdentifier }
                    ));
                }
            }
            catch (Exception ex)
            {
                // Bắn thông báo lỗi
                if (args.UserId.HasValue)
                {
                    var userIdentifier = new UserIdentifier(args.TenantId, args.UserId.Value);
                    AsyncHelper.RunSync(() => _notificationPublisher.PublishAsync("App.ExamParsedError", new MessageNotificationData($"Xử lý đề thi {args.ExamTitle} thất bại: {ex.Message}"), severity: NotificationSeverity.Error, userIds: new[] { userIdentifier }));
                }
            }
            finally
            {
                // Dọn dẹp file nháp
                if (File.Exists(args.FilePath)) File.Delete(args.FilePath);
            }
        }

        private string ExtractTextFromDocx(string filePath)
        {
            var builder = new StringBuilder();
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read))
            using (var wordDoc = WordprocessingDocument.Open(stream, false))
            {
                var body = wordDoc.MainDocumentPart?.Document?.Body;
                if (body == null) return string.Empty;

                foreach (var paragraph in body.Elements<Paragraph>()) builder.AppendLine(paragraph.InnerText);
            }
            return builder.ToString();
        }
    }
}