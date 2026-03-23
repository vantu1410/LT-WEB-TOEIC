using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Abp.BackgroundJobs;
using Abp.AspNetCore.Mvc.Authorization;
using Abp.Domain.Repositories;
using Abp.Domain.Uow;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using TOEICReading4.Controllers;
using TOEICReading4.Exams;
using TOEICReading4.Web.Models.Exam;
using TOEICReading4.Web.Jobs;

namespace TOEICReading4.Web.Controllers
{
    [AbpMvcAuthorize]
    public class ExamController : TOEICReading4ControllerBase
    {
        private readonly IRepository<Exam, int> _examRepository;
        private readonly IRepository<Question, int> _questionRepository;
        private readonly IRepository<Passage, int> _passageRepository;
        private readonly IRepository<ExamAttempt, long> _examAttemptRepository;
        private readonly IRepository<ExamSessionState, long> _examSessionStateRepository;
        private readonly Microsoft.AspNetCore.Hosting.IWebHostEnvironment _webHostEnvironment;
        private readonly ExamParserService _parserService;
        private readonly IDistributedCache _cache;
        private readonly IBackgroundJobManager _backgroundJobManager;

        public ExamController(
            IRepository<Exam, int> examRepository,
            IRepository<Question, int> questionRepository,
            IRepository<Passage, int> passageRepository,
            IRepository<ExamAttempt, long> examAttemptRepository,
            IRepository<ExamSessionState, long> examSessionStateRepository,
            Microsoft.AspNetCore.Hosting.IWebHostEnvironment webHostEnvironment,
            IDistributedCache cache,
            IBackgroundJobManager backgroundJobManager)
        {
            _examRepository = examRepository;
            _questionRepository = questionRepository;
            _passageRepository = passageRepository;
            _examAttemptRepository = examAttemptRepository;
            _examSessionStateRepository = examSessionStateRepository;
            _webHostEnvironment = webHostEnvironment;
            _cache = cache;
            _backgroundJobManager = backgroundJobManager;
            _parserService = new ExamParserService();
        }

        [HttpPost]
        public async Task<IActionResult> UploadAndParse(string examTitle, int duration, string description, IFormFile examFile)
        {
            if (examFile == null || examFile.Length == 0)
            {
                return BadRequest(L("InvalidExamFile"));
            }

            try
            {
                // 1. Lưu file tạm vào thư mục
                string uploadsFolder = Path.Combine(_webHostEnvironment.WebRootPath, "temp_exams");
                if (!Directory.Exists(uploadsFolder))
                {
                    Directory.CreateDirectory(uploadsFolder);
                }

                string uniqueFileName = Guid.NewGuid().ToString() + "_" + examFile.FileName;
                string filePath = Path.Combine(uploadsFolder, uniqueFileName);

                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    await examFile.CopyToAsync(stream);
                }

                // 2. Đưa công việc vào Queue xử lý Background
                await _backgroundJobManager.EnqueueAsync<ExamParseJob, ExamParseJobArgs>(new ExamParseJobArgs
                {
                    FilePath = filePath,
                    ExamTitle = examTitle,
                    Duration = duration,
                    UserId = AbpSession.UserId,
                    TenantId = AbpSession.TenantId
                });

                // 3. Trả về giao diện ngay lập tức
                return Ok(new
                {
                    success = true,
                    message = "Hệ thống đang xử lý đề thi ở chế độ ngầm..."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }

        [HttpGet]
        public IActionResult Generate()
        {
            return View();
        }

        [HttpPost]
        [UnitOfWork]
        public IActionResult GenerateFromBank(string examTitle, int duration, int part5Count, int part6Count, int part7Count)
        {
            var newExam = new Exam
            {
                Title = examTitle,
                DurationMinutes = duration,
                CreatedAt = DateTime.Now
            };

            int examId = _examRepository.InsertAndGetId(newExam);
            int questionNumber = 1;

            // Part 5 (Câu hỏi đơn)
            if (part5Count > 0)
            {
                var part5Questions = _questionRepository.GetAll()
                    .Where(q => q.PartNumber == 5)
                    .OrderBy(q => Guid.NewGuid()) // Bốc ngẫu nhiên
                    .Take(part5Count)
                    .ToList();

                foreach (var q in part5Questions)
                {
                    _questionRepository.Insert(new Question
                    {
                        ExamId = examId,
                        PartNumber = 5,
                        QuestionNumber = questionNumber++,
                        Content = q.Content,
                        OptionA = q.OptionA,
                        OptionB = q.OptionB,
                        OptionC = q.OptionC,
                        OptionD = q.OptionD,
                        CorrectKey = q.CorrectKey
                    });
                }
            }

            // Part 6 (Đoạn văn - Câu hỏi nhóm)
            if (part6Count > 0)
            {
                var allPart6Passages = _passageRepository.GetAllIncluding(p => p.Questions)
                    .Where(p => p.PartNumber == 6 && p.Questions.Any())
                    .OrderBy(p => Guid.NewGuid())
                    .ToList();
                
                int currentP6Count = 0;
                foreach (var p in allPart6Passages)
                {
                    if (currentP6Count >= part6Count) break;

                    int newPassageId = _passageRepository.InsertAndGetId(new Passage
                    {
                        ExamId = examId,
                        PartNumber = 6,
                        Content = p.Content
                    });

                    foreach (var q in p.Questions.OrderBy(x => x.QuestionNumber))
                    {
                        _questionRepository.Insert(new Question
                        {
                            ExamId = examId,
                            PartNumber = 6,
                            QuestionNumber = questionNumber++,
                            PassageId = newPassageId,
                            Content = q.Content,
                            OptionA = q.OptionA,
                            OptionB = q.OptionB,
                            OptionC = q.OptionC,
                            OptionD = q.OptionD,
                            CorrectKey = q.CorrectKey
                        });
                        currentP6Count++;
                    }
                }
            }

            // Part 7 (Đoạn văn - Câu hỏi nhóm)
            if (part7Count > 0)
            {
                var allPart7Passages = _passageRepository.GetAllIncluding(p => p.Questions)
                    .Where(p => p.PartNumber == 7 && p.Questions.Any())
                    .OrderBy(p => Guid.NewGuid())
                    .ToList();
                
                int currentP7Count = 0;
                foreach (var p in allPart7Passages)
                {
                    if (currentP7Count >= part7Count) break;

                    int newPassageId = _passageRepository.InsertAndGetId(new Passage
                    {
                        ExamId = examId,
                        PartNumber = 7,
                        Content = p.Content
                    });

                    foreach (var q in p.Questions.OrderBy(x => x.QuestionNumber))
                    {
                        _questionRepository.Insert(new Question
                        {
                            ExamId = examId,
                            PartNumber = 7,
                            QuestionNumber = questionNumber++,
                            PassageId = newPassageId,
                            Content = q.Content,
                            OptionA = q.OptionA,
                            OptionB = q.OptionB,
                            OptionC = q.OptionC,
                            OptionD = q.OptionD,
                            CorrectKey = q.CorrectKey
                        });
                        currentP7Count++;
                    }
                }
            }

            CurrentUnitOfWork.SaveChanges();

            return Ok(new { success = true, examId });
        }

        [HttpGet]
        public async Task<IActionResult> Preview(int id)
        {
            var exam = await GetExamFromCacheAsync(id);
            return exam == null ? NotFound(L("ExamNotFound")) : View(exam);
        }

        [HttpGet]
        public IActionResult List()
        {
            long? currentUserId = AbpSession.UserId;
            var exams = _examRepository
                .GetAllIncluding(e => e.Questions)
                .OrderByDescending(e => e.CreatedAt)
                .ToList();

            var latestAttempts = currentUserId.HasValue
                ? _examAttemptRepository
                    .GetAll()
                    .Where(a => a.UserId == currentUserId.Value)
                    .OrderByDescending(a => a.CompletedAt)
                    .ToList()
                    .GroupBy(a => a.ExamId)
                    .ToDictionary(g => g.Key, g => g.First())
                : new Dictionary<int, ExamAttempt>();

            var model = exams
                .Select(exam =>
                {
                    latestAttempts.TryGetValue(exam.Id, out var latestAttempt);

                    return new ExamListItemViewModel
                    {
                        Exam = exam,
                        HasAttempt = latestAttempt != null,
                        LatestAttemptId = latestAttempt?.Id,
                        LatestScore = latestAttempt?.Score,
                        LastCompletedAt = latestAttempt?.CompletedAt
                    };
                })
                .ToList();

            return View(model);
        }

        [HttpGet]
        public async Task<IActionResult> Start(int id)
        {
            var exam = await GetExamFromCacheAsync(id);
            return exam == null ? NotFound(L("ExamNotFound")) : View(exam);
        }

        [HttpGet]
        public IActionResult GetSessionState(int examId)
        {
            long currentUserId = AbpSession.UserId ?? 0;
            var sessionState = _examSessionStateRepository
                .FirstOrDefault(s => s.ExamId == examId && s.UserId == currentUserId);

            if (sessionState == null)
            {
                return Ok(new { answers = new Dictionary<int, string>(), timeRemaining = 0 });
            }

            var answers = string.IsNullOrEmpty(sessionState.AnswersJson)
                ? new Dictionary<int, string>()
                : JsonConvert.DeserializeObject<Dictionary<int, string>>(sessionState.AnswersJson);

            return Ok(new { answers, timeRemaining = sessionState.TimeRemainingSeconds });
        }

        [HttpPost]
        public IActionResult SaveSessionState([FromBody] SaveSessionStateDto input)
        {
            if (input == null || input.ExamId <= 0)
            {
                return BadRequest("Invalid input");
            }

            long currentUserId = AbpSession.UserId ?? 0;
            var sessionState = _examSessionStateRepository
                .FirstOrDefault(s => s.ExamId == input.ExamId && s.UserId == currentUserId);

            var answersJson = input.Answers != null
                ? JsonConvert.SerializeObject(input.Answers)
                : "{}";

            if (sessionState == null)
            {
                sessionState = new ExamSessionState
                {
                    ExamId = input.ExamId,
                    UserId = currentUserId,
                    AnswersJson = answersJson,
                    TimeRemainingSeconds = input.TimeRemainingSeconds,
                    LastUpdated = DateTime.Now
                };
                _examSessionStateRepository.Insert(sessionState);
            }
            else
            {
                sessionState.AnswersJson = answersJson;
                sessionState.TimeRemainingSeconds = input.TimeRemainingSeconds;
                sessionState.LastUpdated = DateTime.Now;
                _examSessionStateRepository.Update(sessionState);
            }

            return Ok();
        }

        [HttpPost]
        [UnitOfWork]
        public IActionResult SubmitExam([FromBody] ExamSubmissionDto input)
        {
            if (input == null || input.ExamId <= 0)
            {
                return BadRequest(L("InvalidExamSubmission"));
            }

            var exam = _examRepository
                .GetAllIncluding(e => e.Questions)
                .FirstOrDefault(e => e.Id == input.ExamId);

            if (exam == null)
            {
                return NotFound(L("ExamNotFound"));
            }

            int correct = 0;
            int incorrect = 0;
            int part5Correct = 0;
            int part5Total = 0;
            int part6Correct = 0;
            int part6Total = 0;
            int part7Correct = 0;
            int part7Total = 0;

            foreach (var question in exam.Questions)
            {
                bool isAnswered = input.Answers != null && input.Answers.ContainsKey(question.Id);
                bool isCorrect = false;

                if (isAnswered)
                {
                    if (string.Equals(input.Answers[question.Id], question.CorrectKey, StringComparison.OrdinalIgnoreCase))
                    {
                        correct++;
                        isCorrect = true;
                    }
                    else
                    {
                        incorrect++;
                    }
                }

                if (question.PartNumber == 5)
                {
                    part5Total++;
                    if (isCorrect)
                    {
                        part5Correct++;
                    }
                }
                else if (question.PartNumber == 6)
                {
                    part6Total++;
                    if (isCorrect)
                    {
                        part6Correct++;
                    }
                }
                else if (question.PartNumber == 7)
                {
                    part7Total++;
                    if (isCorrect)
                    {
                        part7Correct++;
                    }
                }
            }

            int totalQuestions = exam.Questions.Count;
            int skipped = totalQuestions - correct - incorrect;
            int score = totalQuestions == 0
                ? 0
                : (int)(Math.Round((double)correct / totalQuestions * 99) * 5);

            if (score == 0 && correct > 0)
            {
                score = 5;
            }

            long currentUserId = AbpSession.UserId ?? 0;
            long attemptId = _examAttemptRepository.InsertAndGetId(new ExamAttempt
            {
                ExamId = exam.Id,
                UserId = currentUserId,
                CompletedAt = DateTime.Now,
                TimeTakenSeconds = Math.Max(0, input.TimeTakenSeconds),
                Score = score,
                CorrectCount = correct,
                IncorrectCount = incorrect,
                SkippedCount = skipped,
                TotalQuestions = totalQuestions,
                Part5Correct = part5Correct,
                Part5Total = part5Total,
                Part6Correct = part6Correct,
                Part6Total = part6Total,
                Part7Correct = part7Correct,
                Part7Total = part7Total
            });

            CurrentUnitOfWork.SaveChanges();

            // Xóa session state sau khi submit
            var sessionState = _examSessionStateRepository.FirstOrDefault(s => s.ExamId == exam.Id && s.UserId == currentUserId);
            if (sessionState != null)
            {
                _examSessionStateRepository.Delete(sessionState);
            }

            return Ok(new
            {
                success = true,
                attemptId,
                targetUrl = Url.Action(nameof(Result), new { id = attemptId })
            });
        }

        [HttpGet]
        public IActionResult Result(long id)
        {
            long currentUserId = AbpSession.UserId ?? 0;
            var attempt = _examAttemptRepository
                .GetAllIncluding(a => a.Exam)
                .FirstOrDefault(a => a.Id == id && a.UserId == currentUserId);

            if (attempt == null)
            {
                return RedirectToAction(nameof(List));
            }

            var model = new ExamResultViewModel
            {
                AttemptId = attempt.Id,
                ExamId = attempt.ExamId,
                ExamTitle = attempt.Exam?.Title,
                CompletedAt = attempt.CompletedAt,
                TimeTakenSeconds = attempt.TimeTakenSeconds,
                Score = attempt.Score,
                CorrectCount = attempt.CorrectCount,
                IncorrectCount = attempt.IncorrectCount,
                SkippedCount = attempt.SkippedCount,
                TotalQuestions = attempt.TotalQuestions,
                Part5 = new PartResultViewModel
                {
                    Correct = attempt.Part5Correct,
                    Total = attempt.Part5Total
                },
                Part6 = new PartResultViewModel
                {
                    Correct = attempt.Part6Correct,
                    Total = attempt.Part6Total
                },
                Part7 = new PartResultViewModel
                {
                    Correct = attempt.Part7Correct,
                    Total = attempt.Part7Total
                }
            };

            return View(model);
        }

        [HttpGet]
        public IActionResult GetResultImage(long id)
        {
            long currentUserId = AbpSession.UserId ?? 0;
            var attempt = _examAttemptRepository
                .GetAllIncluding(a => a.Exam)
                .FirstOrDefault(a => a.Id == id && a.UserId == currentUserId);

            if (attempt == null) return NotFound(L("ExamNotFound"));

            int width = 900;
            int height = 650;

            using (var bitmap = new System.Drawing.Bitmap(width, height))
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                // Cải thiện chất lượng render (Khử răng cưa cho chữ và hình)
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

                // 1. Vẽ nền (Gradient từ Trắng sang Xanh/Tím nhạt để hợp tone màu website)
                using (var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new System.Drawing.Rectangle(0, 0, width, height),
                    System.Drawing.Color.FromArgb(255, 253, 253),
                    System.Drawing.Color.FromArgb(245, 240, 250),
                    System.Drawing.Drawing2D.LinearGradientMode.ForwardDiagonal))
                {
                    graphics.FillRectangle(bgBrush, 0, 0, width, height);
                }

                // 2. Vẽ khung viền (Viền kép sang trọng kiểu chứng chỉ)
                using (var outerPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(15, 35, 75), 12))
                using (var innerPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(212, 175, 55), 3)) // Vàng Gold
                {
                    graphics.DrawRectangle(outerPen, 6, 6, width - 12, height - 12);
                    graphics.DrawRectangle(innerPen, 24, 24, width - 48, height - 48);
                }

                // Các Font chữ
                using (var titleFont = new System.Drawing.Font("Georgia", 34, System.Drawing.FontStyle.Bold))
                using (var subFont = new System.Drawing.Font("Segoe UI", 16, System.Drawing.FontStyle.Italic))
                using (var examFont = new System.Drawing.Font("Segoe UI", 24, System.Drawing.FontStyle.Bold))
                using (var scoreTitleFont = new System.Drawing.Font("Segoe UI", 12, System.Drawing.FontStyle.Bold))
                using (var scoreFont = new System.Drawing.Font("Impact", 52, System.Drawing.FontStyle.Regular))
                using (var textFont = new System.Drawing.Font("Segoe UI", 18, System.Drawing.FontStyle.Regular))
                using (var dateFont = new System.Drawing.Font("Segoe UI", 14, System.Drawing.FontStyle.Regular))
                
                // Các cọ vẽ (Brushes)
                using (var brushNavy = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(15, 35, 75)))
                using (var brushBlack = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(40, 40, 40)))
                using (var brushRed = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(220, 35, 35)))
                using (var brushGray = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(100, 100, 100)))
                using (var brushWhite = new System.Drawing.SolidBrush(System.Drawing.Color.White))
                using (var centerFormat = new System.Drawing.StringFormat { Alignment = System.Drawing.StringAlignment.Center, LineAlignment = System.Drawing.StringAlignment.Center })
                {
                    // 3. Logo - Canh giữa trên cùng
                    int logoSize = 90;
                    int logoX = (width - logoSize) / 2;
                    int logoY = 40;
                    string logoPath = Path.Combine(_webHostEnvironment.WebRootPath, "img", "logo hutech.png");
                    
                    if (System.IO.File.Exists(logoPath))
                    {
                        using (var logoImg = System.Drawing.Image.FromFile(logoPath))
                        {
                            graphics.DrawImage(logoImg, logoX, logoY, logoSize, logoSize);
                        }
                    }
                    else
                    {
                        // Fallback
                        graphics.FillEllipse(brushNavy, logoX, logoY, logoSize, logoSize);
                        graphics.DrawString("LOGO", new System.Drawing.Font("Arial", 16, System.Drawing.FontStyle.Bold), brushWhite, width / 2, logoY + logoSize / 2, centerFormat);
                    }

                    // 4. Các dòng Text nội dung
                    int currentY = 170;
                    
                    graphics.DrawString("CHỨNG NHẬN KẾT QUẢ", titleFont, brushNavy, width / 2, currentY, centerFormat);
                    currentY += 55;

                    graphics.DrawString("Xác nhận thí sinh đã hoàn thành bài thi:", subFont, brushGray, width / 2, currentY, centerFormat);
                    currentY += 45;

                    graphics.DrawString(attempt.Exam?.Title?.ToUpper(), examFont, brushBlack, width / 2, currentY, centerFormat);
                    currentY += 105;

                    // 5. Huy hiệu Điểm số (Hình tròn giống con dấu)
                    int circleSize = 150;
                    int circleX = (width - circleSize) / 2;
                    int circleY = currentY - (circleSize / 2);
                    
                    using (var badgeBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                        new System.Drawing.Rectangle(circleX, circleY, circleSize, circleSize),
                        System.Drawing.Color.FromArgb(255, 240, 245),
                        System.Drawing.Color.FromArgb(255, 200, 220),
                        System.Drawing.Drawing2D.LinearGradientMode.Vertical))
                    using (var badgePen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 75, 145), 4))
                    {
                        graphics.FillEllipse(badgeBrush, circleX, circleY, circleSize, circleSize);
                        graphics.DrawEllipse(badgePen, circleX, circleY, circleSize, circleSize);
                    }

                    graphics.DrawString("ĐIỂM SỐ", scoreTitleFont, brushRed, width / 2, circleY + 35, centerFormat);
                    graphics.DrawString($"{attempt.Score}", scoreFont, brushRed, width / 2, circleY + 85, centerFormat);
                    
                    currentY += 105;

                    // 6. Thông số chi tiết
                    graphics.DrawString($"Số câu đúng: {attempt.CorrectCount} / {attempt.TotalQuestions}", textFont, brushBlack, width / 2, currentY, centerFormat);
                    currentY += 40;

                    TimeSpan timeTaken = TimeSpan.FromSeconds(attempt.TimeTakenSeconds);
                    graphics.DrawString($"Thời gian làm bài: {(int)timeTaken.TotalMinutes:00}:{timeTaken.Seconds:00}", textFont, brushBlack, width / 2, currentY, centerFormat);
                    currentY += 55;

                    // 7. Ngày tháng
                    graphics.DrawString($"Ngày thi: {attempt.CompletedAt:dd/MM/yyyy HH:mm}", dateFont, brushGray, width / 2, currentY, centerFormat);
                }

                using (var ms = new MemoryStream())
                {
                    bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    return File(ms.ToArray(), "image/png");
                }
            }
        }

        // Tạo danh sách các ổ khoá ảo, mỗi ổ khoá tương ứng với 1 đề thi (ExamId)
        private static readonly ConcurrentDictionary<int, SemaphoreSlim> _cacheLocks = new ConcurrentDictionary<int, SemaphoreSlim>();

        // Khối xử lý Redis Caching
        private async Task<Exam> GetExamFromCacheAsync(int id)
        {
            string cacheKey = $"ExamData_{id}";
            Exam exam = null;
            bool isCacheAvailable = true;

            // Cấu hình Newtonsoft giữ nguyên tham chiếu cha-con (tránh lỗi lặp vô tận vòng lặp Object)
            var jsonSettings = new JsonSerializerSettings { PreserveReferencesHandling = PreserveReferencesHandling.Objects };

            try
            {
                var cachedData = await _cache.GetStringAsync(cacheKey);
                if (!string.IsNullOrEmpty(cachedData))
                {
                    // Cache Hit: Đọc thẳng từ Redis Memory
                    return JsonConvert.DeserializeObject<Exam>(cachedData, jsonSettings);
                }
            }
            catch (Exception ex)
            {
                isCacheAvailable = false;
                Logger.Error($"Failed to read from cache for key {cacheKey}", ex);
            }

            // Tới bước này nghĩa là Cache Miss.
            // Cấp 1 chìa khoá cho Đề thi này. Chỉ 1 luồng duy nhất được vào để thao tác với DB.
            SemaphoreSlim cacheLock = _cacheLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
            await cacheLock.WaitAsync();

            try
            {
                // Double-check Locking: 499 Request đứng chờ ở SemaphoreSlim khi được vào đây thì cache đã có rồi.
                // Cần kiểm tra cache lại 1 lần nữa để khỏi phải gọi DB oan uổng.
                if (isCacheAvailable)
                {
                    try
                    {
                        var doubleCheckData = await _cache.GetStringAsync(cacheKey);
                        if (!string.IsNullOrEmpty(doubleCheckData))
                        {
                            return JsonConvert.DeserializeObject<Exam>(doubleCheckData, jsonSettings);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"Failed to double-check cache for key {cacheKey}", ex);
                    }
                }

                // SQL Query: Tách riêng các truy vấn để tránh lỗi Cartesian Product (nhân bản dữ liệu làm chậm Database)
                // Phương pháp này tối ưu tài nguyên SQL Server và RAM cho hệ thống
                exam = _examRepository.FirstOrDefault(id);
                if (exam != null)
                {
                    exam.Questions = _questionRepository.GetAllList(q => q.ExamId == id);
                    exam.Passages = _passageRepository.GetAllList(p => p.ExamId == id);

                    if (isCacheAvailable)
                    {
                        try
                        {
                            var serializedExam = JsonConvert.SerializeObject(exam, jsonSettings);
                            await _cache.SetStringAsync(cacheKey, serializedExam, new DistributedCacheEntryOptions
                            {
                                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
                            });
                        }
                        catch (Exception ex)
                        {
                            Logger.Error($"Failed to write to cache for key {cacheKey}", ex);
                        }
                    }
                }
            }
            finally
            {
                // Xong việc thì nhả khoá ra cho request kế tiếp đi vào
                cacheLock.Release();
            }

            return exam;
        }

        [HttpPost]
        public async Task<IActionResult> UpdateQuestion([FromBody] Question input)
        {
            var question = await _questionRepository.GetAsync(input.Id);
            question.Content = input.Content;
            question.OptionA = input.OptionA;
            question.OptionB = input.OptionB;
            question.OptionC = input.OptionC;
            question.OptionD = input.OptionD;
            question.CorrectKey = input.CorrectKey;
            await _questionRepository.UpdateAsync(question);
            
            try
            {
                await _cache.RemoveAsync($"ExamData_{question.ExamId}"); // Clear Cache
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to remove cache for key ExamData_{question.ExamId}", ex);
            }
            return Ok(new { success = true });
        }

        [HttpPost]
        public async Task<IActionResult> Delete(int id)
        {
            await _examAttemptRepository.DeleteAsync(a => a.ExamId == id);
            await _questionRepository.DeleteAsync(q => q.ExamId == id);
            await _passageRepository.DeleteAsync(p => p.ExamId == id);
            await _examRepository.DeleteAsync(id);
            
            try
            {
                await _cache.RemoveAsync($"ExamData_{id}"); // Clear Cache
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to remove cache for key ExamData_{id}", ex);
            }
            return Ok(new { success = true });
        }
    }
}
