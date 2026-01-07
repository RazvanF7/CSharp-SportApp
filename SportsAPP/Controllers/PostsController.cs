using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SportsAPP.Data;
using SportsAPP.Models;
using SportsAPP.Services;

namespace SportsAPP.Controllers
{
    public class PostsController : Controller
    {
        private readonly ApplicationDbContext db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IWebHostEnvironment _env;
        private readonly IContentModerationService _moderationService;
        private readonly IRateLimitService _rateLimitService;

        public PostsController(
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager,
            IWebHostEnvironment env,
            IContentModerationService moderationService,
            IRateLimitService rateLimitService)
        {
            db = context;
            _userManager = userManager;
            _env = env;
            _moderationService = moderationService;
            _rateLimitService = rateLimitService;
        }

        // GET: Posts
        // Feed personalizat postarile de la persoanele urmarite + propriile postări
        public async Task<IActionResult> Index()
        {
            var currentUserId = _userManager.GetUserId(User);

            if (currentUserId == null)
            {
                // Daca userul nu e autentificat, arata doar postarile de la conturi publice
                var allPosts = await db.Posts
                    .Include(p => p.User)
                    .Include(p => p.Comments)
                    .Include(p => p.Likes)
                    .Where(p => p.User!.IsPublic) // Only public accounts
                    .OrderByDescending(p => p.Date)
                    .ToListAsync();

                return View(allPosts);
            }

            // Ia id-urile userilor pe care le urmeaza userul curent
            var followingIds = await db.Follows
                .Where(f => f.FollowerId == currentUserId)
                .Select(f => f.FollowingId)
                .ToListAsync();

            // Ia toate postarile cu filtrare
            var posts = await db.Posts
                .Include(p => p.User)
                .Include(p => p.Comments)
                .Include(p => p.Likes)
                .Where(p => 
                    p.UserId == currentUserId || // Postarile userului
                    followingIds.Contains(p.UserId!) || // Postari de la urmariti
                    p.User!.IsPublic) // Postari de la conturi publice
                .OrderByDescending(p => p.Date)
                .ToListAsync();

            // Trimite info la view pentru mesajul de starea goala
            ViewBag.IsFollowingAnyone = followingIds.Any();
            ViewBag.HasOwnPosts = posts.Any(p => p.UserId == currentUserId);

            return View(posts);
        }

        // GET: Posts/Show/5
        // Afisare o postare cu toate comentariile
        public async Task<IActionResult> Show(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var post = await db.Posts
                .Include(p => p.User)
                .Include(p => p.Comments)
                    .ThenInclude(c => c.User)
                .Include(p => p.Likes)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (post == null)
            {
                return NotFound();
            }

            var currentUserId = _userManager.GetUserId(User);

            // Verificare daca postarea e publica sau privata
            if (!post.User!.IsPublic)
            {
                // Daca userul nu e autentificat, arata doar postarile de la conturi publice
                if (currentUserId == null)
                {
                    TempData["message"] = "Trebuie să fii autentificat pentru a vedea această postare.";
                    TempData["messageType"] = "alert-warning";
                    return RedirectToAction("Index");
                }

                if (post.UserId != currentUserId && !User.IsInRole("Admin"))
                {
                    // Verificare daca userul urmareste autorul postarii
                    var isFollowing = await db.Follows
                        .AnyAsync(f => f.FollowerId == currentUserId && f.FollowingId == post.UserId);

                    if (!isFollowing)
                    {
                        TempData["message"] = "Acest utilizator are contul privat. Trebuie să îl urmărești pentru a vedea postările.";
                        TempData["messageType"] = "alert-warning";
                        return RedirectToAction("Index");
                    }
                }
            }

            // Verifica daca userul a dat like la postarea curenta
            if (currentUserId != null)
            {
                ViewBag.HasLiked = post.Likes.Any(l => l.UserId == currentUserId);
            }

            return View(post);
        }

        // GET: Posts/New
        [Authorize(Roles = "User,Admin")]
        public IActionResult New()
        {
            return View();
        }

        // POST: Posts/Create
        [HttpPost]
        [Authorize(Roles = "User,Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("Title,Content,MediaType")] Post post, IFormFile? mediaFile)
        {
            if (ModelState.IsValid)
            {
                var userId = _userManager.GetUserId(User)!;

                // Check rate limit
                if (!await _rateLimitService.IsAllowedAsync(userId, RateLimitType.Post))
                {
                    var remaining = _rateLimitService.GetRemainingCount(userId, RateLimitType.Post);
                    TempData["message"] = "Ai atins limita de postări! Poți posta din nou peste câteva minute.";
                    TempData["messageType"] = "alert-warning";
                    return View("New", post);
                }

                // Moderare continut
                var contentToModerate = $"{post.Title} {post.Content}";
                var moderationResult = await _moderationService.ModerateAsync(contentToModerate);
                
                if (!moderationResult.IsApproved)
                {
                    TempData["message"] = $"Postarea a fost blocată: {moderationResult.Reason}";
                    TempData["messageType"] = "alert-danger";
                    return View("New", post);
                }

                post.Date = DateTime.Now;
                post.UserId = userId;

                // Upload media file daca exista
                if (mediaFile != null && mediaFile.Length > 0)
                {
                    var uploadsFolder = Path.Combine(_env.WebRootPath, "uploads");
                    
                    // Determinam folderul in functie de tipul de media
                    var mediaFolder = post.MediaType == MediaType.Image ? "images" : "videos";
                    var targetFolder = Path.Combine(uploadsFolder, mediaFolder);
                    
                    // Cream folderul daca nu exista
                    if (!Directory.Exists(targetFolder))
                    {
                        Directory.CreateDirectory(targetFolder);
                    }

                    // Generam un nume unic pentru fisier
                    var fileName = Guid.NewGuid().ToString() + Path.GetExtension(mediaFile.FileName);
                    var filePath = Path.Combine(targetFolder, fileName);

                    // Salvam fisierul
                    using (var stream = new FileStream(filePath, FileMode.Create))
                    {
                        await mediaFile.CopyToAsync(stream);
                    }

                    // Salvam calea relativa in baza de date
                    post.MediaPath = $"/uploads/{mediaFolder}/{fileName}";
                }

                db.Add(post);
                await db.SaveChangesAsync();
                TempData["message"] = "Postarea a fost adăugată cu succes!";
                TempData["messageType"] = "alert-success";
                return RedirectToAction(nameof(Index));
            }

            return View("New", post);
        }

        // GET: Posts/Edit/5
        [Authorize(Roles = "User,Admin")]
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var post = await db.Posts.FindAsync(id);
            
            if (post == null)
            {
                return NotFound();
            }

            // Verificam daca userul curent este owner-ul sau admin
            if (post.UserId != _userManager.GetUserId(User) && !User.IsInRole("Admin"))
            {
                TempData["message"] = "Nu aveți dreptul să editați această postare!";
                TempData["messageType"] = "alert-danger";
                return RedirectToAction(nameof(Index));
            }

            return View(post);
        }

        // POST: Posts/Edit/5
        [HttpPost]
        [Authorize(Roles = "User,Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, [Bind("Id,Title,Content,MediaType,MediaPath,Date,UserId")] Post post, IFormFile? mediaFile)
        {
            if (id != post.Id)
            {
                return NotFound();
            }

            // Verificam daca userul curent este owner-ul sau admin
            if (post.UserId != _userManager.GetUserId(User) && !User.IsInRole("Admin"))
            {
                TempData["message"] = "Nu aveți dreptul să editați această postare!";
                TempData["messageType"] = "alert-danger";
                return RedirectToAction(nameof(Index));
            }

            if (ModelState.IsValid)
            {
                // Check content moderation for edited content
                var contentToModerate = $"{post.Title} {post.Content}";
                var moderationResult = await _moderationService.ModerateAsync(contentToModerate);
                
                if (!moderationResult.IsApproved)
                {
                    TempData["message"] = $"Modificarea a fost blocată: {moderationResult.Reason}";
                    TempData["messageType"] = "alert-danger";
                    return View(post);
                }

                try
                {
                    // Upload nou fisier media daca exista
                    if (mediaFile != null && mediaFile.Length > 0)
                    {
                        // Stergem vechiul fisier daca exista
                        if (!string.IsNullOrEmpty(post.MediaPath))
                        {
                            var oldFilePath = Path.Combine(_env.WebRootPath, post.MediaPath.TrimStart('/'));
                            if (System.IO.File.Exists(oldFilePath))
                            {
                                System.IO.File.Delete(oldFilePath);
                            }
                        }

                        var uploadsFolder = Path.Combine(_env.WebRootPath, "uploads");
                        var mediaFolder = post.MediaType == MediaType.Image ? "images" : "videos";
                        var targetFolder = Path.Combine(uploadsFolder, mediaFolder);
                        
                        if (!Directory.Exists(targetFolder))
                        {
                            Directory.CreateDirectory(targetFolder);
                        }

                        var fileName = Guid.NewGuid().ToString() + Path.GetExtension(mediaFile.FileName);
                        var filePath = Path.Combine(targetFolder, fileName);

                        using (var stream = new FileStream(filePath, FileMode.Create))
                        {
                            await mediaFile.CopyToAsync(stream);
                        }

                        post.MediaPath = $"/uploads/{mediaFolder}/{fileName}";
                    }

                    db.Update(post);
                    await db.SaveChangesAsync();
                    TempData["message"] = "Postarea a fost modificată cu succes!";
                    TempData["messageType"] = "alert-success";
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!PostExists(post.Id))
                    {
                        return NotFound();
                    }
                    else
                    {
                        throw;
                    }
                }
                return RedirectToAction(nameof(Index));
            }

            return View(post);
        }

        // POST: Posts/Delete/5
        [HttpPost, ActionName("Delete")]
        [Authorize(Roles = "User,Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var post = await db.Posts.FindAsync(id);
            
            if (post == null)
            {
                return NotFound();
            }

            // Verificam daca userul curent este owner-ul sau admin
            if (post.UserId != _userManager.GetUserId(User) && !User.IsInRole("Admin"))
            {
                TempData["message"] = "Nu aveți dreptul să ștergeți această postare!";
                TempData["messageType"] = "alert-danger";
                return RedirectToAction(nameof(Index));
            }

            // Stergem fisierul media daca exista
            if (!string.IsNullOrEmpty(post.MediaPath))
            {
                var filePath = Path.Combine(_env.WebRootPath, post.MediaPath.TrimStart('/'));
                if (System.IO.File.Exists(filePath))
                {
                    System.IO.File.Delete(filePath);
                }
            }

            db.Posts.Remove(post);
            await db.SaveChangesAsync();
            TempData["message"] = "Postarea a fost ștearsă cu succes!";
            return RedirectToAction(nameof(Index));
        }

        private bool PostExists(int id)
        {
            return db.Posts.Any(e => e.Id == id);
        }
    }
}
