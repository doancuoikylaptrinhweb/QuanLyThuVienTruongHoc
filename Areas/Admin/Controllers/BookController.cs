    using Microsoft.AspNetCore.Authorization;
    using Microsoft.AspNetCore.Mvc;
    using Microsoft.AspNetCore.Mvc.Rendering;
    using PagedList.Core;
    using LibraryManagement.Models;
    using LibraryManagement.Services;

    namespace LibraryManagement.Areas.Admin.Controllers
    {
        [Area("Admin")]
        [Authorize(Roles = "Admin,Librarian")] // Phân quyền cấp CONTROLLER: Admin và Thủ thư
        public class BookController : AdminBaseController
        {
            private readonly DataContext _context;
            private readonly DocumentIndexer _indexer;
            private readonly BookInventoryService _inventory;

            public BookController(DataContext context, DocumentIndexer indexer, BookInventoryService inventory)
            {
                _context = context;
                _indexer = indexer;
                _inventory = inventory;
            }

            private void SafeSyncBookRag(long bookId, bool removeOnly = false)
            {
                try
                {
                    if (removeOnly)
                        _indexer.RemoveBookAsync(bookId).GetAwaiter().GetResult();
                    else
                        _indexer.SyncBookAsync(bookId).GetAwaiter().GetResult();
                }
                catch
                {
                    DocumentRetriever.Invalidate();
                }
            }

            // 1. HIỂN THỊ DANH SÁCH SÁCH CÓ TÌM KIẾM THEO MÃ & PHÂN TRANG (Lab 08)
            [HttpGet]
            [Authorize(Roles = "Admin,Librarian")]
            public IActionResult Index(string? keyword, int page = 1)
            {
                int pageSize = 10;
                var query = _context.Books.AsQueryable();

                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    string term = keyword.Trim().ToLower();
                    query = query.Where(b =>
                        (b.Title != null && b.Title.ToLower().Contains(term)) ||
                        (b.BookCode != null && b.BookCode.ToLower().Contains(term)) ||
                        (b.Summary != null && b.Summary.ToLower().Contains(term))
                    );
                    ViewBag.Keyword = keyword;
                }

                var books = query.OrderByDescending(b => b.BookID);
                PagedList<tblBook> models = new PagedList<tblBook>(books, page, pageSize);

                ViewBag.Categories = _context.Categories.ToDictionary(c => c.CategoryID, c => c.CategoryName ?? "");
                ViewBag.Authors = _context.Authors.ToDictionary(a => a.AuthorID, a => a.AuthorName ?? "");
                ViewBag.Publishers = _context.Publishers.ToDictionary(p => p.PublisherID, p => p.PublisherName ?? "");

                // Thống kê tồn kho
                ViewBag.TotalTitles = _context.Books.Count();
                ViewBag.TotalCopies = _context.Books.Sum(b => (int?)b.Quantity) ?? 0;
                ViewBag.TotalAvailable = _context.Books.Sum(b => (int?)b.AvailableQuantity) ?? 0;
                ViewBag.TotalBorrowed = _context.BorrowDetails.Count(d => !d.IsReturned);

                return View(models);
            }

            // 2. THÊM MỚI SÁCH (GET)
            [HttpGet]
            [Authorize(Roles = "Admin,Librarian")]
            public IActionResult Create()
            {
                ViewBag.CategoryList = new SelectList(_context.Categories.Where(c => c.IsActive == true), "CategoryID", "CategoryName");
                ViewBag.AuthorList = new SelectList(_context.Authors.Where(a => a.IsActive == true), "AuthorID", "AuthorName");
                ViewBag.PublisherList = new SelectList(_context.Publishers.Where(p => p.IsActive == true), "PublisherID", "PublisherName");
                PopulateLocationViewBags(null, null);

                // Dự kiến mã sách
                long nextId = (_context.Books.Max(b => (long?)b.BookID) ?? 0) + 1;
                ViewBag.PreviewBookCode = $"MS{nextId:D4}";

                return View();
            }

            private static string? NormalizeFloor(string? floor)
            {
                if (string.IsNullOrWhiteSpace(floor)) return null;
                return floor.Trim();
            }

            private static string? NormalizeShelfCode(string? shelfCode)
            {
                if (string.IsNullOrWhiteSpace(shelfCode)) return null;
                string cleaned = shelfCode.Trim();
                if (cleaned.StartsWith("Kệ ", StringComparison.OrdinalIgnoreCase))
                    cleaned = cleaned.Substring(3).Trim();
                else if (cleaned.StartsWith("Ke ", StringComparison.OrdinalIgnoreCase))
                    cleaned = cleaned.Substring(3).Trim();
                return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned.ToUpperInvariant();
            }

            private void PopulateLocationViewBags(string? selectedFloor, string? selectedShelf)
            {
                var defaultFloors = new[] { "Tầng 1", "Tầng 2", "Tầng 3" };
                var defaultShelvesByFloor = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Tầng 1"] = new[] { "A1", "A2", "A3", "A4", "B1", "B2" },
                    ["Tầng 2"] = new[] { "B1", "B2", "B3", "C1", "C2", "C3", "C4" },
                    ["Tầng 3"] = new[] { "C1", "C2", "D1", "D2", "D3", "D4" }
                };

                var savedLocations = _context.Books
                    .Where(b => b.Floor != null || b.ShelfCode != null)
                    .Select(b => new { b.Floor, b.ShelfCode })
                    .ToList();

                var floorSet = new HashSet<string>(defaultFloors, StringComparer.OrdinalIgnoreCase);
                foreach (var loc in savedLocations)
                {
                    if (!string.IsNullOrWhiteSpace(loc.Floor))
                        floorSet.Add(loc.Floor.Trim());
                }
                if (!string.IsNullOrWhiteSpace(selectedFloor))
                    floorSet.Add(selectedFloor.Trim());

                var sortedFloors = floorSet
                    .OrderBy(f =>
                    {
                        var digits = new string(f.Where(char.IsDigit).ToArray());
                        return int.TryParse(digits, out int num) ? num : int.MaxValue;
                    })
                    .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var shelvesMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var fl in sortedFloors)
                {
                    var shelfSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (defaultShelvesByFloor.TryGetValue(fl, out var defaults))
                    {
                        foreach (var s in defaults) shelfSet.Add(s);
                    }
                    foreach (var loc in savedLocations)
                    {
                        if (string.Equals(loc.Floor?.Trim(), fl, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(loc.ShelfCode))
                        {
                            var normalized = NormalizeShelfCode(loc.ShelfCode);
                            if (normalized != null) shelfSet.Add(normalized);
                        }
                    }
                    if (string.Equals(selectedFloor?.Trim(), fl, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(selectedShelf))
                    {
                        var normalized = NormalizeShelfCode(selectedShelf);
                        if (normalized != null) shelfSet.Add(normalized);
                    }
                    shelvesMap[fl] = shelfSet.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
                }

                ViewBag.FloorOptions = sortedFloors;
                ViewBag.ShelvesByFloorJson = System.Text.Json.JsonSerializer.Serialize(shelvesMap);
                ViewBag.SelectedFloor = NormalizeFloor(selectedFloor) ?? "";
                ViewBag.SelectedShelf = NormalizeShelfCode(selectedShelf) ?? "";
            }

            // 2. THÊM MỚI SÁCH (POST) - KIỂM TRA KHÓA NGOẠI & KHỞI TẠO TỒN KHO
            [HttpPost]
            [Authorize(Roles = "Admin,Librarian")]
            public IActionResult Create(tblBook book)
            {
                // Kiểm tra ràng buộc khóa ngoại (Foreign Key Integrity)
                if (!_context.Categories.Any(c => c.CategoryID == book.CategoryID))
                {
                    ModelState.AddModelError("CategoryID", "Thể loại sách được chọn không tồn tại hoặc đã bị xóa!");
                }

                if (!_context.Authors.Any(a => a.AuthorID == book.AuthorID))
                {
                    ModelState.AddModelError("AuthorID", "Tác giả được chọn không tồn tại hoặc đã bị xóa!");
                }

                if (!_context.Publishers.Any(p => p.PublisherID == book.PublisherID))
                {
                    ModelState.AddModelError("PublisherID", "Nhà xuất bản được chọn không tồn tại hoặc đã bị xóa!");
                }

                if (book.Quantity < 0)
                {
                    ModelState.AddModelError("Quantity", "Số lượng nhập kho không thể là số âm!");
                }

                book.Floor = NormalizeFloor(book.Floor);
                book.ShelfCode = NormalizeShelfCode(book.ShelfCode);

                if (book.Floor != null && book.Floor.Length > 50)
                {
                    ModelState.AddModelError("Floor", "Tên tầng không được vượt quá 50 ký tự!");
                }
                if (book.ShelfCode != null && book.ShelfCode.Length > 30)
                {
                    ModelState.AddModelError("ShelfCode", "Mã kệ không được vượt quá 30 ký tự!");
                }

                if (ModelState.IsValid)
                {
                    book.CreatedDate = DateTime.Now;
                    book.IsActive = true;
                    book.AvailableQuantity = book.Quantity; // Ban đầu số sách khả dụng bằng tổng số sách
                    _context.Books.Add(book);
                    _context.SaveChanges();

                    // Tự động gán mã sách chuẩn nếu để trống
                    if (string.IsNullOrWhiteSpace(book.BookCode))
                    {
                        book.BookCode = $"MS{book.BookID:D4}";
                        _context.Books.Update(book);
                        _context.SaveChanges();
                    }

                    SafeSyncBookRag(book.BookID);
                    TempData["Success"] = $"Thêm mới thành công sách [{book.Code}] '{book.Title}' (Tổng kho: {book.Quantity})!";
                    return RedirectToAction(nameof(Index));
                }

                ViewBag.CategoryList = new SelectList(_context.Categories.Where(c => c.IsActive == true), "CategoryID", "CategoryName");
                ViewBag.AuthorList = new SelectList(_context.Authors.Where(a => a.IsActive == true), "AuthorID", "AuthorName");
                ViewBag.PublisherList = new SelectList(_context.Publishers.Where(p => p.IsActive == true), "PublisherID", "PublisherName");
                PopulateLocationViewBags(book.Floor, book.ShelfCode);
                return View(book);
            }

            // 3. CHỈNH SỬA SÁCH (GET)
            [HttpGet]
            [Authorize(Roles = "Admin,Librarian")]
            public IActionResult Edit(long id)
            {
                var book = _context.Books.Find(id);
                if (book == null)
                {
                    TempData["Error"] = "Không tìm thấy thông tin cuốn sách yêu cầu!";
                    return RedirectToAction(nameof(Index));
                }

                ViewBag.CategoryList = new SelectList(_context.Categories, "CategoryID", "CategoryName", book.CategoryID);
                ViewBag.AuthorList = new SelectList(_context.Authors, "AuthorID", "AuthorName", book.AuthorID);
                ViewBag.PublisherList = new SelectList(_context.Publishers, "PublisherID", "PublisherName", book.PublisherID);

                var snap = _inventory.GetSnapshotAsync(id).GetAwaiter().GetResult();
                ViewBag.CurrentlyBorrowed = snap?.ActualBorrowedCount ?? 0;
                PopulateLocationViewBags(book.Floor, book.ShelfCode);

                return View(book);
            }

            // 3. CHỈNH SỬA SÁCH (POST) - ĐỒNG BỘ TỒN KHO & BẢO TOÀN DỮ LIỆU
            [HttpPost]
            [Authorize(Roles = "Admin,Librarian")]
            public IActionResult Edit(tblBook book)
            {
                var existingBook = _context.Books.Find(book.BookID);
                if (existingBook == null) return NotFound();

                // Kiểm tra số sách đang được mượn
                var snap = _inventory.GetSnapshotAsync(book.BookID).GetAwaiter().GetResult();
                int currentlyBorrowed = snap?.ActualBorrowedCount ?? 0;

                // Quy tắc bảo toàn dữ liệu: Tổng kho không thể nhỏ hơn số sách đang cho mượn
                if (book.Quantity < currentlyBorrowed)
                {
                    ModelState.AddModelError("Quantity", $"Không thể giảm tổng số lượng xuống {book.Quantity} vì đang có {currentlyBorrowed} cuốn đang được bạn đọc mượn!");
                }

                // Kiểm tra khóa ngoại
                if (!_context.Categories.Any(c => c.CategoryID == book.CategoryID))
                {
                    ModelState.AddModelError("CategoryID", "Thể loại được chọn không hợp lệ!");
                }
                if (!_context.Authors.Any(a => a.AuthorID == book.AuthorID))
                {
                    ModelState.AddModelError("AuthorID", "Tác giả được chọn không hợp lệ!");
                }
                if (!_context.Publishers.Any(p => p.PublisherID == book.PublisherID))
                {
                    ModelState.AddModelError("PublisherID", "Nhà xuất bản được chọn không hợp lệ!");
                }

                book.Floor = NormalizeFloor(book.Floor);
                book.ShelfCode = NormalizeShelfCode(book.ShelfCode);

                if (book.Floor != null && book.Floor.Length > 50)
                {
                    ModelState.AddModelError("Floor", "Tên tầng không được vượt quá 50 ký tự!");
                }
                if (book.ShelfCode != null && book.ShelfCode.Length > 30)
                {
                    ModelState.AddModelError("ShelfCode", "Mã kệ không được vượt quá 30 ký tự!");
                }

                if (ModelState.IsValid)
                {
                    existingBook.Title = book.Title;
                    existingBook.CategoryID = book.CategoryID;
                    existingBook.AuthorID = book.AuthorID;
                    existingBook.PublisherID = book.PublisherID;
                    existingBook.PublishYear = book.PublishYear;
                    existingBook.Floor = book.Floor;
                    existingBook.ShelfCode = book.ShelfCode;
                    existingBook.Summary = book.Summary;
                    existingBook.Contents = book.Contents;
                    existingBook.Images = book.Images;
                    existingBook.PostOrder = book.PostOrder;
                    existingBook.IsActive = book.IsActive ?? true;

                    // Đồng bộ số lượng tồn kho: AvailableQuantity = Quantity mới - Số sách đang cho mượn
                    existingBook.Quantity = book.Quantity;
                    existingBook.AvailableQuantity = Math.Max(0, book.Quantity - currentlyBorrowed);

                    _context.SaveChanges();
                    SafeSyncBookRag(existingBook.BookID);
                    TempData["Success"] = $"Cập nhật thành công sách [{existingBook.Code}]! Tồn kho khả dụng: {existingBook.AvailableQuantity}/{existingBook.Quantity}.";
                    return RedirectToAction(nameof(Index));
                }

                ViewBag.CategoryList = new SelectList(_context.Categories, "CategoryID", "CategoryName", book.CategoryID);
                ViewBag.AuthorList = new SelectList(_context.Authors, "AuthorID", "AuthorName", book.AuthorID);
                ViewBag.PublisherList = new SelectList(_context.Publishers, "PublisherID", "PublisherName", book.PublisherID);
                ViewBag.CurrentlyBorrowed = currentlyBorrowed;
                PopulateLocationViewBags(book.Floor, book.ShelfCode);

                return View(book);
            }

            // 4. BẬT / TẮT TRẠNG THÁI LƯU HÀNH SÁCH (ACTIVE / INACTIVE)
            [HttpPost]
            [Authorize(Roles = "Admin,Librarian")]
            public IActionResult ToggleActive(long id)
            {
                var book = _context.Books.Find(id);
                if (book == null) return NotFound();

                book.IsActive = !(book.IsActive ?? false);
                _context.SaveChanges();
                SafeSyncBookRag(book.BookID, removeOnly: book.IsActive != true);

                string statusText = (book.IsActive == true) ? "Hiển thị lưu hành" : "Ẩn khỏi danh mục";
                TempData["Success"] = $"Đã chuyển trạng thái sách [{book.Code}] thành: {statusText}!";
                return RedirectToAction(nameof(Index));
            }

            // 5. XÓA SÁCH: BẢO TOÀN DỮ LIỆU & ÁP DỤNG SOFT DELETE KHI ĐÃ CÓ LỊCH SỬ
            [HttpPost]
            [Authorize(Roles = "Admin")] // Giới hạn chỉ Admin tối cao
            public IActionResult Delete(long id)
            {
                var book = _context.Books.Find(id);
                if (book == null)
                {
                    TempData["Error"] = "Không tìm thấy cuốn sách cần xóa!";
                    return RedirectToAction(nameof(Index));
                }

                // QUY TẮC 1: Nếu sách đang có người mượn chưa trả -> TUYỆT ĐỐI CHẶN XÓA
                // (Không tính phiếu "Đã trả", "Từ chối" hoặc "Đã hủy")
                int unreturnedCount = (
                    from d in _context.BorrowDetails
                    join t in _context.BorrowTickets on d.TicketID equals t.TicketID
                    where d.BookID == id
                          && !d.IsReturned
                          && t.Status != "Đã trả"
                          && t.Status != "Từ chối"
                          && t.Status != "Đã hủy"
                    select d.DetailID
                ).Count();
                if (unreturnedCount > 0)
                {
                    TempData["Error"] = $"Không thể xóa sách [{book.Code}] vì đang có {unreturnedCount} cuốn đang được mượn chưa hoàn kho! Vui lòng thu hồi sách trước.";
                    return RedirectToAction(nameof(Index));
                }

                // QUY TẮC 2: Nếu sách đã từng có lịch sử mượn trả -> ÁP DỤNG SOFT DELETE ĐỂ BẢO TOÀN DỮ LIỆU
                bool hasBorrowHistory = _context.BorrowDetails.Any(d => d.BookID == id);
                if (hasBorrowHistory)
                {
                    book.IsActive = false; // Xóa mềm: Ngừng lưu hành
                    _context.SaveChanges();
                    SafeSyncBookRag(book.BookID, removeOnly: true);
                    TempData["Success"] = $"Sách [{book.Code}] '{book.Title}' đã có lịch sử mượn trả trong hệ thống. Để bảo toàn toàn vẹn dữ liệu tham chiếu, hệ thống đã chuyển sang chế độ XÓA MỀM (Ngừng lưu hành)!";
                    return RedirectToAction(nameof(Index));
                }

                // QUY TẮC 3: Sách mới chưa từng phát sinh bất kỳ liên kết phiếu mượn nào -> Xóa cứng an toàn
                _context.Books.Remove(book);
                _context.SaveChanges();
                SafeSyncBookRag(id, removeOnly: true);
                TempData["Success"] = $"Đã xóa vĩnh viễn sách [{book.Code}] khỏi thư viện!";
                return RedirectToAction(nameof(Index));
            }

            // 6. KIỂM ĐỊNH & ĐỒNG BỘ TỒN KHO NGUYÊN TỬ (Inventory Reconciliation & Self-Healing)
            [HttpPost]
            [Authorize(Roles = "Admin,Librarian")]
            public IActionResult SyncInventory()
            {
                int totalBooks = _context.Books.Count();
                int correctedCount = _inventory.ReconcileAllAsync().GetAwaiter().GetResult();

                if (correctedCount > 0)
                {
                    TempData["Success"] = $"Đồng bộ tồn kho hoàn tất! Đã hiệu chỉnh lại số lượng khả dụng cho {correctedCount} đầu sách có sai lệch.";
                }
                else
                {
                    TempData["Success"] = $"Kiểm định kho hoàn tất: Toàn bộ {totalBooks} đầu sách đều đồng bộ chính xác 100% với dữ liệu mượn trả!";
                }

                return RedirectToAction(nameof(Index));
            }
        }
    }
