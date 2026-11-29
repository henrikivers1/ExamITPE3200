using GalacticSlicer.DAL;
using GalacticSlicer.Models;
using Microsoft.AspNetCore.Mvc;
using GalacticSlicer.ViewModels;
using Microsoft.AspNetCore.Authorization;
using GalacticSlicer.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace GalacticSlicer.Controllers;

public class PlanetController : Controller
{
    private readonly IPlanetRepository _planetRepository;
    private readonly ILogger<PlanetController> _logger;
    private readonly IChallengeCompletionService _completionService;
    private readonly UserManager<IdentityUser> _userManager;
    private readonly IPlanetProgressService _planetProgressService;
    private readonly IPlayerProgressService _progressService;
    private readonly IQuestionService _questionService;
    private readonly IRankService _rankService;

    public PlanetController(
        IPlanetRepository planetRepository,
        ILogger<PlanetController> logger,
        IChallengeCompletionService completionService,
        UserManager<IdentityUser> userManager,
        IPlanetProgressService planetProgressService,
        IPlayerProgressService progressService,
        IQuestionService questionService,
        IRankService rankService)
    {
        _planetRepository = planetRepository;
        _logger = logger;
        _completionService = completionService;
        _userManager = userManager;
        _planetProgressService = planetProgressService;
        _progressService = progressService;
        _questionService = questionService;
        _rankService = rankService;
    }

    // GET: /Planet - Display the Galaxy map with unlocked and locked planets
    public async Task<IActionResult> Index()
    {
        // Get all planets from the database
        var planets = await _planetRepository.GetAll();

        // Handle errors if the planets could not be retrieved
        if (planets == null)
        {
            _logger.LogError(
                "[PlanetController] Planet list not found while executing GetAll()");

            return NotFound();
        }

        // Get the currently logged-in user's ID
        var userId = _userManager.GetUserId(User);

        // Visitors who are not logged in do not have player progress
        PlayerProgress? progress = null;
        var completedPlanetIds = new HashSet<int>();

        if (userId != null)
        {
            // Load the player's saved Credits, XP and rank from SQLite
            progress = await _progressService
                .GetOrCreateProgressAsync(userId);

            // Planets whose mission the player has already passed
            completedPlanetIds = await _completionService
                .GetCompletedPlanetIdsAsync(userId);
        }

        // Convert database planets into ViewModels for the Galaxy page
        var viewModels = planets.Select(p => new PlanetViewModel
        {
            PlanetId = p.PlanetId,
            Name = p.Name,
            CssClass = p.CssClass,
            StepLabel = $"Chapter {p.Order}",
            IsCompleted = completedPlanetIds.Contains(p.PlanetId),

            // The first planet is always unlocked.
            // Other planets unlock when the player has enough XP.
            IsUnlocked = p.Order == 1 ||
                (progress != null &&
                 _planetProgressService.IsPlanetUnlocked(p, progress))

        }).ToList();

        // Send the planet data and unlock status to the Razor View
        return View(viewModels);
    }


    // GET: /Planet/Mission/1 - the mission (exam) for one planet
    public async Task<IActionResult> Mission(int id)
    {
        var planet = await _planetRepository.GetPlanetById(id);

        if (planet == null)
        {
            _logger.LogError(
                "[PlanetController] Planet not found for PlanetId {PlanetId}",
                id);

            return NotFound();
        }

        // Visitors have no progress; logged-in players get their saved XP and rank
        var userId = _userManager.GetUserId(User);
        PlayerProgress? progress = userId == null
            ? null
            : await _progressService.GetOrCreateProgressAsync(userId);

        // The first planet is always available, the others need a login and enough XP
        if (planet.Order != 1)
        {
            if (progress == null)
            {
                return Challenge();
            }

            if (!_planetProgressService.IsPlanetUnlocked(planet, progress))
            {
                _logger.LogWarning(
                    "[PlanetController] User {UserId} attempted to access locked Planet {PlanetId}",
                    userId, id);

                TempData["ErrorMessage"] = $"{planet.Name} is still locked. Earn more XP to unlock it.";
                return RedirectToAction(nameof(Index));
            }
        }

        // 10 random questions from the planet's subject (questions.json only, never user-made ones)
        var questions = QuestionService.PickRandom(
            await _questionService.GetPlanetPoolAsync(planet));

        // Remember which questions were handed out, so SubmitMission only accepts answers to these
        TempData[MissionKey(planet.PlanetId)] =
            string.Join(",", questions.Select(q => q.ChallengeId));

        var xpRange = _rankService.GetXpRange(progress?.ExperiencePoints ?? 0);

        var model = new MissionViewModel
        {
            Planet = planet,
            PassPercent = ChallengeCompletionService.PassPercent,
            XpReward = ChallengeCompletionService.XpPerMission,
            Rank = progress?.Rank ?? "Outsider",
            ExperiencePoints = progress?.ExperiencePoints ?? 0,
            XpForCurrentRank = xpRange.Current,
            XpForNextRank = xpRange.Next,

            // Credits for passing the mission
            CreditReward = ChallengeCompletionService.CreditsForMission(planet.Order),

            // Options are shuffled so the correct answer isn't always in the same place
            Questions = questions
                .Select(c => new MissionQuestionViewModel
                {
                     ChallengeId = c.ChallengeId,
                     Question = c.Question,
                     Options = QuestionService.ShuffledOptions(c)
                })
                .ToList()
        };

        return View(model);
    }


    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SubmitMission(
        [FromBody] MissionSubmissionViewModel submission)
    {
        if (submission == null || !ModelState.IsValid)
        {
            _logger.LogWarning("[PlanetController] Invalid mission submission");
            return BadRequest("Invalid submission.");
        }

        var planet = await _planetRepository
            .GetPlanetById(submission.PlanetId);

        if (planet == null)
        {
            _logger.LogWarning("[PlanetController] Mission submitted for unknown Planet {PlanetId}", submission.PlanetId);
            return NotFound("Planet not found.");
        }

        // Get the authenticated player's ID
        var userId = _userManager.GetUserId(User);

        if (userId == null)
            return Unauthorized();

        // Retrieve the player's saved progression
        var progress = await _progressService
            .GetOrCreateProgressAsync(userId);

        // Prevent submissions to planets the player has not unlocked
        if (!_planetProgressService.IsPlanetUnlocked(planet, progress))
        {
            _logger.LogWarning(
                "[PlanetController] User {UserId} attempted to submit locked Planet {PlanetId}",
                userId, planet.PlanetId);

            return Forbid();
        }

        // The questions Mission() handed out for this planet (stored in TempData, removed once read)
        if (TempData[MissionKey(planet.PlanetId)] is not string servedList)
            return BadRequest("This mission has expired. Reload the page to get new questions.");

        var servedIds = servedList.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(int.Parse)
            .ToList();

        // Load them from the planet's question pool, in the order they were asked
        var pool = await _questionService.GetPlanetPoolAsync(planet);
        var challenges = servedIds
            .Select(id => pool.FirstOrDefault(c => c.ChallengeId == id))
            .OfType<Challenge>()
            .ToList();

        // A mission needs actual questions in the database
        if (challenges.Count == 0)
        {
            _logger.LogWarning("[PlanetController] Mission {PlanetId} has no challenges", planet.PlanetId);
            return BadRequest("This mission has no challenges.");
        }

        var answers = submission.Answers;

        if (answers == null || answers.Count != challenges.Count)
        {
            _logger.LogWarning("[PlanetController] Wrong number of answers for Planet {PlanetId}", planet.PlanetId);
            return BadRequest("All questions must be answered.");
        }

        // Reject duplicate IDs or questions that weren't handed out
        var expectedIds = challenges.Select(c => c.ChallengeId).ToHashSet();
        var submittedIds = answers.Select(a => a.ChallengeId).ToList();

        if (submittedIds.Count != submittedIds.Distinct().Count() ||
            submittedIds.Any(id => !expectedIds.Contains(id)))
        {
            _logger.LogWarning("[PlanetController] Invalid challenge ids in submission for Planet {PlanetId}", planet.PlanetId);
            return BadRequest("Invalid challenge IDs.");
        }

        // Server-side answer validation
        int correctCount = challenges.Count(challenge =>
        {
            var answer = answers.First(a =>
                a.ChallengeId == challenge.ChallengeId);

            return string.Equals(
                answer.SelectedAnswer,
                challenge.CorrectAnswer,
                StringComparison.OrdinalIgnoreCase);
        });

        double percent = correctCount * 100.0 / challenges.Count;
        bool passed = percent >= ChallengeCompletionService.PassPercent;

        _logger.LogInformation(
            "[PlanetController] User {UserId} submitted Planet {PlanetId}: {Correct}/{Total}, passed {Passed}",
            userId, planet.PlanetId, correctCount, challenges.Count, passed);


        // Remember the values before the rewards, so the result screen can show what was earned
        int xpBefore = progress.ExperiencePoints;
        int creditsBefore = progress.Credits;
        string rankBefore = progress.Rank;

        // Award rewards only when the mission is passed
        if (passed)
        {
            // Send the answers to the service for server-side verification
            var submittedAnswers = answers.ToDictionary(
                a => a.ChallengeId,
                a => a.SelectedAnswer ?? string.Empty);

            // Save correct answers, Credits, XP, and mission completion atomically
            bool saved = await _completionService.CompletePassedMissionAsync(
                userId,
                planet.PlanetId,
                submittedAnswers);

            if (!saved)
            {
                _logger.LogError(
                    "[PlanetController] Failed to save mission rewards for Planet {PlanetId}",
                    planet.PlanetId);

                return StatusCode(
                    500,
                    "Mission results could not be saved.");
            }
        }

        // Every graded attempt goes into the mission history, passed or not.
        // A failed save is logged by the service and doesn't stop the player from seeing the result.
        await _completionService.SaveAttemptAsync(
            userId, planet.PlanetId, correctCount, challenges.Count, passed);

        // Review for the result screen: the correct answer and explanation for every question
        var review = challenges.Select(challenge =>
        {
            var selected = answers.First(a => a.ChallengeId == challenge.ChallengeId).SelectedAnswer;

            return new
            {
                question = challenge.Question,
                selectedAnswer = selected,
                correctAnswer = challenge.CorrectAnswer,
                isCorrect = string.Equals(selected, challenge.CorrectAnswer,
                    StringComparison.OrdinalIgnoreCase),
                explanation = challenge.Explanation
            };
        });

        // The service saved the rewards on the same tracked PlayerProgress object,
        // so progress now holds the new XP, Credits and rank
        var xpRange = _rankService.GetXpRange(progress.ExperiencePoints);

        return Json(new
        {
            passed,
            correctCount,
            totalQuestions = challenges.Count,
            percent = Math.Round(percent, 1),
            review,
            // Real rewards (0 when the mission was already completed before)
            awardedXp = progress.ExperiencePoints - xpBefore,
            awardedCredits = progress.Credits - creditsBefore,
            experiencePoints = progress.ExperiencePoints,
            rank = progress.Rank,
            rankedUp = progress.Rank != rankBefore,
            xpForCurrentRank = xpRange.Current,
            xpForNextRank = xpRange.Next
        });
    }
    // ---------- Manage planets (CRUD) ----------

    // The planet looks that have CSS in site.css (Planet.CssClass)
    private static readonly string[] PlanetStyles =
        { "tatooine", "naboo", "coruscant", "kamino", "hoth", "endor" };

    private async Task LoadPlanetDropdowns(Planet? planet = null)
    {
        var subjects = (await _questionService.GetSubjectsAsync()).Select(s => s.Subject);
        ViewBag.Subjects = new SelectList(subjects, planet?.Subject);

        // Value "tatooine", text "Tatooine"
        var styles = PlanetStyles.Select(s => new { Value = s, Text = char.ToUpper(s[0]) + s[1..] });
        ViewBag.Styles = new SelectList(styles, "Value", "Text", planet?.CssClass);
    }

    // Domain rules for planets, checked on the server for both Create and Edit
    private async Task ValidatePlanetRules(Planet planet)
    {
        // Every planet except the one being edited
        var others = (await _planetRepository.GetAll() ?? Enumerable.Empty<Planet>())
            .Where(p => p.PlanetId != planet.PlanetId)
            .ToList();

        if (others.Any(p => p.Order == planet.Order))
        {
            ModelState.AddModelError(nameof(planet.Order),
                $"Chapter {planet.Order} is already used by another planet.");
        }

        if (others.Any(p => string.Equals(p.Name, planet.Name, StringComparison.OrdinalIgnoreCase)))
        {
            ModelState.AddModelError(nameof(planet.Name), "A planet with this name already exists.");
        }

        // Missions pick questions by subject, so two planets can't share one
        if (planet.Subject != null && others.Any(p => p.Subject == planet.Subject))
        {
            ModelState.AddModelError(nameof(planet.Subject), "Another planet already uses this subject.");
        }

        if (planet.Subject != null &&
            !(await _questionService.GetSubjectsAsync()).Any(s => s.Subject == planet.Subject))
        {
            ModelState.AddModelError(nameof(planet.Subject), "Please choose a subject from the list.");
        }

        if (!PlanetStyles.Contains(planet.CssClass))
        {
            ModelState.AddModelError(nameof(planet.CssClass), "Please choose a planet look.");
        }
    }

    // A planet in the Create/Edit form, and the form's values back as a planet (without its challenges)
    private static PlanetFormViewModel ToFormViewModel(Planet planet) => new PlanetFormViewModel
    {
        PlanetId = planet.PlanetId,
        Name = planet.Name,
        Description = planet.Description,
        Order = planet.Order,
        CssClass = planet.CssClass,
        Subject = planet.Subject
    };

    private static Planet ToPlanet(PlanetFormViewModel model) => new Planet
    {
        PlanetId = model.PlanetId,
        Name = model.Name,
        Description = model.Description,
        Order = model.Order,
        CssClass = model.CssClass,
        Subject = model.Subject
    };

    // Domain rule: the first planet and planets that still have mission questions can't be deleted
    private static bool CanDeletePlanet(Planet planet) =>
        planet.Order != 1 && (planet.Challenges == null || planet.Challenges.Count == 0);

    // Turns a planet into one row for the Manage and Delete pages
    private static PlanetManageViewModel ToManageRow(Planet planet) => new PlanetManageViewModel
    {
        Planet = planet,
        QuestionCount = planet.Challenges?.Count ?? 0,
        CanDelete = CanDeletePlanet(planet)
    };
    // GET: /Planet/Manage - table of all planets with Edit and Delete buttons
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Manage()
    {
        var planets = await _planetRepository.GetAll();
        if (planets == null)
        {
            _logger.LogError("[PlanetController] Planet list not found while executing Manage()");
            return NotFound();
        }

        return View(planets.Select(ToManageRow).ToList());
    }

    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Create()
    {
        // Suggest the next free chapter and a default look
        var planets = await _planetRepository.GetAll() ?? Enumerable.Empty<Planet>();
        var planet = new Planet
        {
            Order = planets.Any() ? planets.Max(p => p.Order) + 1 : 1,
            CssClass = PlanetStyles[0]
        };

        await LoadPlanetDropdowns(planet);
        return View(ToFormViewModel(planet));
    }

    [HttpPost]
    [Authorize(Roles = "Admin")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(PlanetFormViewModel model)
    {
        // A new planet always gets a new id and no questions (questions.json is linked by DBInit)
        var planet = ToPlanet(model);
        planet.PlanetId = 0;

        await ValidatePlanetRules(planet);

        if (ModelState.IsValid)
        {
            try
            {
                await _planetRepository.Create(planet);
                TempData["SuccessMessage"] = $"{planet.Name} was added to the galaxy.";
                return RedirectToAction(nameof(Manage));
            }
            catch (Exception)
            {
                // The repository already logged the full exception
                ModelState.AddModelError(string.Empty, "Could not save the planet. Please try again.");
            }
        }
        _logger.LogWarning("[PlanetController] Planet creation failed for {Name}", planet.Name);

        // The form is shown again, so the dropdowns need their items again
        await LoadPlanetDropdowns(planet);
        return View(model);
    }
    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Edit(int id)
    {
        var planet = await _planetRepository.GetPlanetById(id);
        if (planet == null)
        {
            _logger.LogError("[PlanetController] Planet not found when editing PlanetId {PlanetId}", id);
            return NotFound();
        }

        await LoadPlanetDropdowns(planet);
        return View(ToFormViewModel(planet));
    }

    [HttpPost]
    [Authorize(Roles = "Admin")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, PlanetFormViewModel model)
    {
        var planet = ToPlanet(model);
        if (id != planet.PlanetId)
        {
            _logger.LogWarning("[PlanetController] Edit id mismatch: route {RouteId}, form {FormId}", id, planet.PlanetId);
            return BadRequest();
        }

        var existing = await _planetRepository.GetPlanetById(id);
        if (existing == null)
        {
            return NotFound();
        }

        await ValidatePlanetRules(planet);

        // Domain rule: the starting planet must stay chapter 1, or new players have nothing to play
        if (existing.Order == 1 && planet.Order != 1)
        {
            ModelState.AddModelError(nameof(planet.Order), "The starting planet must stay chapter 1.");
        }

        if (ModelState.IsValid)
        {
            try
            {
                // Copy only the fields the form edits
                existing.Name = planet.Name;
                existing.Order = planet.Order;
                existing.Subject = planet.Subject;
                existing.CssClass = planet.CssClass;
                existing.Description = planet.Description;

                await _planetRepository.Update(existing);
                TempData["SuccessMessage"] = $"{existing.Name} was updated.";
                return RedirectToAction(nameof(Manage));
            }
            catch (Exception)
            {
                ModelState.AddModelError(string.Empty, "Could not update the planet. Please try again.");
            }
        }
        _logger.LogWarning("[PlanetController] Planet update failed for PlanetId {PlanetId}", id);

        await LoadPlanetDropdowns(planet);
        return View(model);
    }

    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Delete(int id)
    {
        var planet = await _planetRepository.GetPlanetById(id);
        if (planet == null)
        {
            _logger.LogError("[PlanetController] Planet not found when deleting PlanetId {PlanetId}", id);
            return NotFound();
        }

        return View(ToManageRow(planet));
    }

    [HttpPost, ActionName("Delete")]
    [Authorize(Roles = "Admin")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(int id)
    {
        var planet = await _planetRepository.GetPlanetById(id);
        if (planet == null)
        {
            return NotFound();
        }

        // Checked again here: the page hides the button, but a POST can be sent without the page
        if (!CanDeletePlanet(planet))
        {
            _logger.LogWarning("[PlanetController] Blocked deletion of Planet {PlanetId}", id);
            TempData["ErrorMessage"] = $"{planet.Name} can't be deleted: it is the first planet or it still has mission questions.";
            return RedirectToAction(nameof(Manage));
        }

        try
        {
            if (!await _planetRepository.Delete(id))
            {
                return NotFound();
            }
        }
        catch (Exception)
        {
            _logger.LogWarning("[PlanetController] Planet deletion failed for PlanetId {PlanetId}", id);
            TempData["ErrorMessage"] = "Could not delete the planet. Please try again.";
            return RedirectToAction(nameof(Manage));
        }

        TempData["SuccessMessage"] = $"{planet.Name} was removed from the galaxy.";
        return RedirectToAction(nameof(Manage));
    }
    // TempData key for the questions handed out for one planet's mission
    private static string MissionKey(int planetId) => $"MissionQuestions{planetId}";

}
