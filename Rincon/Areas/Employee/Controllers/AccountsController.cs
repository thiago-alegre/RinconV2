using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Rincon.DataAccess.Data;
using Rincon.Infrastructure;
using Rincon.Models;
using Rincon.Models.ViewModels;
using Rincon.Utilities;
using Rincon.Utilities.Enums;
using System.Security.Claims;

namespace Rincon.Areas.Employee.Controllers;

[Area("Employee"), Authorize(Roles = SD.Role_Admin + "," + SD.Role_Employee)]
public class AccountsController : Controller
{
    private readonly ApplicationDbContext _db;

    public AccountsController(ApplicationDbContext db)
    {
        _db = db;
    }

    public IActionResult Index()
    {
        return View();
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var request = DataTableRequest.From(Request);
        var query = AccountLedger.Accounts(_db);
        var recordsTotal = await query.CountAsync();

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = DataTableSearchTerm.Create(request.Search);
            var date = search.Date;
            var matchesActive = search.EqualsLabel("Activa") ||
                (!search.EqualsLabel("Inactiva") && search.MatchesLabel("Activa"));
            var matchesInactive = search.EqualsLabel("Inactiva") ||
                (!search.EqualsLabel("Activa") && search.MatchesLabel("Inactiva"));

            query = query.Where(account =>
                EF.Functions.ILike(account.FullName, search.Pattern) ||
                EF.Functions.ILike(account.DNI, search.Pattern) ||
                (account.Phone != null && EF.Functions.ILike(account.Phone, search.Pattern)) ||
                (account.Address != null && EF.Functions.ILike(account.Address, search.Pattern)) ||
                (search.HasNumber && (account.DebtValue == search.Number || account.LastPaymentAmountValue == search.Number)) ||
                (date != null && (
                    (account.DebtSinceValue.HasValue &&
                        account.DebtSinceValue.Value.Day == date.Day &&
                        account.DebtSinceValue.Value.Month == date.Month &&
                        (!date.Year.HasValue || account.DebtSinceValue.Value.Year == date.Year.Value)) ||
                    (account.LastPaymentDateValue.HasValue &&
                        account.LastPaymentDateValue.Value.Day == date.Day &&
                        account.LastPaymentDateValue.Value.Month == date.Month &&
                        (!date.Year.HasValue || account.LastPaymentDateValue.Value.Year == date.Year.Value)))) ||
                (matchesActive && account.isActive) ||
                (matchesInactive && !account.isActive));
        }

        var recordsFiltered = await query.CountAsync();

        query = request.OrderColumn switch
        {
            0 => request.IsAscending
                ? query.OrderBy(account => account.FullName)
                : query.OrderByDescending(account => account.FullName),
            1 => request.IsAscending
                ? query.OrderBy(account => account.Phone)
                : query.OrderByDescending(account => account.Phone),
            2 => request.IsAscending
                ? query.OrderBy(account => account.DebtValue)
                : query.OrderByDescending(account => account.DebtValue),
            3 => request.IsAscending
                ? query.OrderBy(account => account.DebtSinceValue)
                : query.OrderByDescending(account => account.DebtSinceValue),
            4 => request.IsAscending
                ? query.OrderBy(account => account.LastPaymentDateValue)
                : query.OrderByDescending(account => account.LastPaymentDateValue),
            5 => request.IsAscending
                ? query.OrderBy(account => account.LastPaymentAmountValue)
                : query.OrderByDescending(account => account.LastPaymentAmountValue),
            6 => request.IsAscending
                ? query.OrderBy(account => account.isActive)
                : query.OrderByDescending(account => account.isActive),
            _ => query.OrderBy(account => account.FullName)
        };

        var accounts = await query
            .Skip(request.Start)
            .Take(request.Length)
            .ToListAsync();

        var debtSummaries = await GetDebtSummariesAsync(accounts.Select(account => account.Id));
        var data = accounts.Select(account =>
        {
            var debt = debtSummaries.GetValueOrDefault(account.Id, DebtSummary.Empty);

            return new
            {
                account.Id,
                account.FullName,
                account.Phone,
                account.isActive,
                debt = debt.Amount,
                debtSince = debt.Since?.ToString("dd/MM/yyyy"),
                lastPaymentDate = account.LastPaymentDateValue?.ToString("dd/MM/yyyy HH:mm"),
                lastPaymentAmount = account.LastPaymentAmountValue
            };
        });

        return Json(new
        {
            draw = request.Draw,
            recordsTotal,
            recordsFiltered,
            data
        });
    }

    [HttpGet]
    public async Task<IActionResult> Upsert(int? id)
    {
        if (!id.HasValue)
        {
            return View(new PersonalAccount { OperationId = Guid.NewGuid() });
        }

        var account = await _db.PersonalAccounts.FindAsync(id.Value);
        return account is null ? NotFound() : View(account);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Upsert(PersonalAccount input)
    {
        if (input.Id == 0 && (!input.OperationId.HasValue || input.OperationId == Guid.Empty))
        {
            return BadRequest();
        }

        if (input.Id == 0)
        {
            var previous = await _db.PersonalAccounts.AsNoTracking()
                .FirstOrDefaultAsync(account => account.OperationId == input.OperationId);
            if (previous is not null)
            {
                TempData["success"] = "La cuenta ya había sido registrada";
                return RedirectToAction(nameof(Detail), new { id = previous.Id });
            }

            var normalizedDni = input.DNI?.Trim();
            if (!string.IsNullOrWhiteSpace(normalizedDni) &&
                await _db.PersonalAccounts.AsNoTracking().AnyAsync(account => account.DNI.Trim() == normalizedDni))
            {
                ModelState.AddModelError(nameof(input.DNI), "Ya existe una cuenta personal con ese DNI");
            }
        }

        if (input.Id == 0)
        {
            BusinessInput.Money(ModelState, nameof(input.OpeningBalance), input.OpeningBalance);
        }

        if (!ModelState.IsValid)
        {
            return View(input);
        }

        PersonalAccount account;

        if (input.Id == 0)
        {
            account = new PersonalAccount { OperationId = input.OperationId };
            account.OpeningBalance = input.OpeningBalance;
            _db.PersonalAccounts.Add(account);
        }
        else
        {
            var existingAccount = await _db.PersonalAccounts.FindAsync(input.Id);

            if (existingAccount is null)
            {
                return NotFound();
            }

            account = existingAccount;
        }

        account.FullName = input.FullName.Trim();
        account.DNI = input.DNI!.Trim();
        account.Phone = string.IsNullOrWhiteSpace(input.Phone) ? null : input.Phone.Trim();
        account.Address = string.IsNullOrWhiteSpace(input.Address) ? null : input.Address.Trim();
        account.isActive = input.isActive;

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception exception) when (input.Id == 0 && ProductionSafety.IsDatabaseConflict(exception))
        {
            _db.ChangeTracker.Clear();
            var previous = await _db.PersonalAccounts.AsNoTracking()
                .FirstOrDefaultAsync(item => item.OperationId == input.OperationId);
            if (previous is null) throw;
            TempData["success"] = "La cuenta ya había sido registrada";
            return RedirectToAction(nameof(Detail), new { id = previous.Id });
        }
        TempData["success"] = "Cuenta personal guardada correctamente";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Detail(int id)
    {
        var account = await _db.PersonalAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id);

        if (account is null)
        {
            return NotFound();
        }

        var summary = (await GetDebtSummariesAsync(new[] { id }))
            .GetValueOrDefault(id, DebtSummary.Empty);

        return View(new PersonalAccountDetailVM
        {
            Account = account,
            CurrentDebt = summary.Amount,
            CurrentCredit = summary.Credit,
            DebtSince = summary.Since
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Pay(PersonalAccountSettleVM input)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (input.OperationId == Guid.Empty) return BadRequest();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var previous = await _db.PersonalAccountPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OperationId == input.OperationId);
        if (previous is not null)
        {
            if (previous.UserId != userId || previous.PersonalAccountId != input.Id) return Conflict();
            TempData["success"] = "El pago ya había sido registrado";
            return RedirectToAction(nameof(Detail), new { id = previous.PersonalAccountId });
        }
        if (!ModelState.IsValid || input.Notes?.Length > 500) return BadRequest();
        var accountExists = await _db.PersonalAccounts.AnyAsync(account => account.Id == input.Id && account.isActive);

        if (!accountExists)
        {
            return NotFound();
        }

        var summary = (await GetDebtSummariesAsync(new[] { input.Id }))
            .GetValueOrDefault(input.Id, DebtSummary.Empty);

        if (summary.Amount <= 0)
        {
            TempData["error"] = "La cuenta no tiene deuda pendiente";
            return RedirectToAction(nameof(Detail), new { id = input.Id });
        }

        var amount = summary.Amount;

        if (!string.IsNullOrWhiteSpace(input.AmountText) &&
            (!DecimalParser.TryParse(input.AmountText, out amount) || amount <= 0))
        {
            TempData["error"] = "Ingrese un monto válido";
            return RedirectToAction(nameof(Detail), new { id = input.Id });
        }

        if (!BusinessInput.IsMoney(amount)) return BadRequest();

        if (amount > summary.Amount)
        {
            TempData["error"] = "El pago no puede superar la deuda pendiente";
            return RedirectToAction(nameof(Detail), new { id = input.Id });
        }

        if (input.PaymentMethod is not PaymentMethod.Efectivo and not PaymentMethod.Transferencia)
        {
            TempData["error"] = "Seleccione efectivo o transferencia";
            return RedirectToAction(nameof(Detail), new { id = input.Id });
        }

        _db.PersonalAccountPayments.Add(new PersonalAccountPayment
        {
            OperationId = input.OperationId,
            PersonalAccountId = input.Id,
            Amount = amount,
            Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim(),
            Date = DateTime.Now,
            PaymentMethod = input.PaymentMethod,
            UserId = userId
        });

        try
        {
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (Exception exception) when (ProductionSafety.IsDatabaseConflict(exception))
        {
            await transaction.RollbackAsync();
            _db.ChangeTracker.Clear();
            var saved = await _db.PersonalAccountPayments.AsNoTracking()
                .FirstOrDefaultAsync(payment => payment.OperationId == input.OperationId);
            if (saved is null || saved.UserId != userId || saved.PersonalAccountId != input.Id) throw;
            TempData["success"] = "El pago ya había sido registrado";
            return RedirectToAction(nameof(Detail), new { id = saved.PersonalAccountId });
        }
        TempData["success"] = "Pago registrado correctamente";
        return RedirectToAction(nameof(Detail), new { id = input.Id });
    }

    [HttpGet, Authorize(Roles = SD.Role_Admin)]
    public async Task<IActionResult> EditPayment(int id)
    {
        var payment = await _db.PersonalAccountPayments.AsNoTracking()
            .Include(item => item.PersonalAccount)
            .FirstOrDefaultAsync(item => item.Id == id);

        if (payment is null) return NotFound();
        if (payment.IsVoided)
        {
            TempData["error"] = "El pago ya se encuentra anulado";
            return RedirectToAction(nameof(Detail), new { id = payment.PersonalAccountId });
        }

        return View(new PersonalAccountPaymentChangeVM
        {
            PaymentId = payment.Id,
            AccountId = payment.PersonalAccountId,
            AccountName = payment.PersonalAccount?.FullName ?? "Cuenta personal",
            OriginalAmount = payment.Amount,
            OriginalDate = payment.Date,
            AmountText = payment.Amount.ToString("0.00", System.Globalization.CultureInfo.CurrentCulture),
            PaymentMethod = payment.PaymentMethod,
            Notes = payment.Notes
        });
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Roles = SD.Role_Admin)]
    public async Task<IActionResult> EditPayment(PersonalAccountPaymentChangeVM input)
    {
        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 500 || input.Notes?.Length > 500)
        {
            TempData["error"] = "Ingresá un motivo válido para modificar el pago";
            return RedirectToAction(nameof(EditPayment), new { id = input.PaymentId });
        }

        if (!DecimalParser.TryParse(input.AmountText, out var amount) || amount <= 0 || !BusinessInput.IsMoney(amount))
        {
            TempData["error"] = "Ingresá un monto válido";
            return RedirectToAction(nameof(EditPayment), new { id = input.PaymentId });
        }

        if (input.PaymentMethod is not PaymentMethod.Efectivo and not PaymentMethod.Transferencia)
        {
            TempData["error"] = "Seleccione efectivo o transferencia";
            return RedirectToAction(nameof(EditPayment), new { id = input.PaymentId });
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var payment = await _db.PersonalAccountPayments
            .FirstOrDefaultAsync(item => item.Id == input.PaymentId);
        if (payment is null) return NotFound();
        if (payment.IsVoided)
        {
            TempData["error"] = "El pago ya se encuentra anulado";
            return RedirectToAction(nameof(Detail), new { id = payment.PersonalAccountId });
        }

        var summary = (await GetDebtSummariesAsync(new[] { payment.PersonalAccountId }))
            .GetValueOrDefault(payment.PersonalAccountId, DebtSummary.Empty);
        if (amount > summary.Amount + payment.Amount)
        {
            TempData["error"] = "El pago corregido no puede superar la deuda disponible";
            return RedirectToAction(nameof(EditPayment), new { id = payment.Id });
        }

        var reason = input.Reason.Trim();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        payment.IsVoided = true;
        payment.VoidedAt = DateTime.Now;
        payment.VoidReason = $"Modificado: {reason}";
        payment.VoidedByUserId = userId;

        _db.PersonalAccountPayments.Add(new PersonalAccountPayment
        {
            OperationId = Guid.NewGuid(),
            PersonalAccountId = payment.PersonalAccountId,
            Amount = amount,
            PaymentMethod = input.PaymentMethod,
            Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim(),
            Date = payment.Date,
            UserId = userId,
            ReplacesPaymentId = payment.Id
        });

        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
        TempData["success"] = "Pago modificado correctamente";
        return RedirectToAction(nameof(Detail), new { id = payment.PersonalAccountId });
    }

    [HttpGet, Authorize(Roles = SD.Role_Admin)]
    public async Task<IActionResult> VoidPayment(int id)
    {
        var payment = await _db.PersonalAccountPayments.AsNoTracking()
            .Include(item => item.PersonalAccount)
            .FirstOrDefaultAsync(item => item.Id == id);
        if (payment is null) return NotFound();
        if (payment.IsVoided)
        {
            TempData["error"] = "El pago ya se encuentra anulado";
            return RedirectToAction(nameof(Detail), new { id = payment.PersonalAccountId });
        }

        return View(new PersonalAccountPaymentChangeVM
        {
            PaymentId = payment.Id,
            AccountId = payment.PersonalAccountId,
            AccountName = payment.PersonalAccount?.FullName ?? "Cuenta personal",
            OriginalAmount = payment.Amount,
            OriginalDate = payment.Date,
            PaymentMethod = payment.PaymentMethod,
            Notes = payment.Notes
        });
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Roles = SD.Role_Admin)]
    public async Task<IActionResult> VoidPayment(int paymentId, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500) return BadRequest();
        await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var payment = await _db.PersonalAccountPayments.FirstOrDefaultAsync(item => item.Id == paymentId);
        if (payment is null) return NotFound();
        if (!payment.IsVoided)
        {
            payment.IsVoided = true;
            payment.VoidedAt = DateTime.Now;
            payment.VoidReason = reason.Trim();
            payment.VoidedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            await _db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        TempData["success"] = "Pago anulado correctamente";
        return RedirectToAction(nameof(Detail), new { id = payment.PersonalAccountId });
    }

    [HttpGet]
    public async Task<IActionResult> GetSaleDetails(int id)
    {
        var request = DataTableRequest.From(Request);
        var saleBalances = await GetSaleBalancesAsync(id);
        var query = _db.DirectSaleItems
            .AsNoTracking()
            .Where(item =>
                item.DirectSale.PersonalAccountId == id &&
                item.DirectSale.PaymentMethod == PaymentMethod.CuentaPersonal);

        var recordsTotal = await query.CountAsync();

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = DataTableSearchTerm.Create(request.Search);
            var date = search.Date;
            var matchingSaleIds = saleBalances
                .Where(item => search.MatchesLabel(GetSaleStatus(item.Value).Text))
                .Select(item => item.Key)
                .ToList();

            query = query.Where(item =>
                EF.Functions.ILike(item.ProductName, search.Pattern) ||
                (search.HasNumber && item.Quantity == search.Number) ||
                (search.HasNumber && item.UnitPrice == search.Number) ||
                (search.HasNumber && item.Subtotal == search.Number) ||
                (date != null &&
                    item.DirectSale.Date.Day == date.Day &&
                    item.DirectSale.Date.Month == date.Month &&
                    (!date.Year.HasValue || item.DirectSale.Date.Year == date.Year.Value) &&
                    (!date.Hour.HasValue || item.DirectSale.Date.Hour == date.Hour.Value) &&
                    (!date.Minute.HasValue || item.DirectSale.Date.Minute == date.Minute.Value)) ||
                matchingSaleIds.Contains(item.DirectSaleId));
        }

        var recordsFiltered = await query.CountAsync();

        query = request.OrderColumn switch
        {
            0 => request.IsAscending
                ? query.OrderBy(item => item.DirectSale.Date)
                : query.OrderByDescending(item => item.DirectSale.Date),
            1 => request.IsAscending
                ? query.OrderBy(item => item.ProductName)
                : query.OrderByDescending(item => item.ProductName),
            2 => request.IsAscending
                ? query.OrderBy(item => item.Quantity)
                : query.OrderByDescending(item => item.Quantity),
            3 => request.IsAscending
                ? query.OrderBy(item => item.UnitPrice)
                : query.OrderByDescending(item => item.UnitPrice),
            4 => request.IsAscending
                ? query.OrderBy(item => item.Subtotal)
                : query.OrderByDescending(item => item.Subtotal),
            _ => query.OrderByDescending(item => item.DirectSale.Date)
        };

        var rows = await query
            .Skip(request.Start)
            .Take(request.Length)
            .Select(item => new
            {
                item.DirectSaleId,
                item.DirectSale.Date,
                item.ProductName,
                item.Quantity,
                item.UnitPrice,
                item.Subtotal,
                ReturnedQuantity = item.ReturnItems.Sum(value => value.Quantity),
                ReturnedTotal = item.ReturnItems.Sum(value => value.Subtotal),
                CanCancel = (item.DirectSale.Returns.Sum(value => (decimal?)value.Total) ?? 0m) < item.DirectSale.Total
            })
            .ToListAsync();

        var data = rows.Select(item =>
        {
            var balance = saleBalances.GetValueOrDefault(item.DirectSaleId);
            var status = item.ReturnedQuantity >= item.Quantity
                ? (Text: "Anulada", ClassName: "status-inactive")
                : item.ReturnedQuantity > 0
                    ? (Text: "Anulación parcial", ClassName: "status-warning")
                    : GetSaleStatus(balance);

            return new
            {
                date = item.Date.ToString("dd/MM/yyyy HH:mm"),
                product = item.ProductName,
                quantity = item.ReturnedQuantity > 0
                    ? $"{DisplayFormatting.Quantity(item.Quantity)} · anulada {DisplayFormatting.Quantity(item.ReturnedQuantity)}"
                    : DisplayFormatting.Quantity(item.Quantity),
                item.UnitPrice,
                subtotal = item.Subtotal - item.ReturnedTotal,
                status = status.Text,
                statusClass = status.ClassName,
                saleId = item.DirectSaleId,
                canCancel = item.CanCancel
            };
        });

        return Json(new
        {
            draw = request.Draw,
            recordsTotal,
            recordsFiltered,
            data
        });
    }

    [HttpGet]
    public async Task<IActionResult> GetCancellations(int id)
    {
        var request = DataTableRequest.From(Request);
        var query = _db.DirectSaleReturns
            .AsNoTracking()
            .Where(item => item.DirectSale.PersonalAccountId == id);
        var recordsTotal = await query.CountAsync();

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = DataTableSearchTerm.Create(request.Search);
            query = query.Where(item =>
                (item.Reason != null && EF.Functions.ILike(item.Reason, search.Pattern)) ||
                item.Items.Any(detail => EF.Functions.ILike(detail.ProductName, search.Pattern)) ||
                (search.HasNumber && (item.Total == search.Number || item.DirectSaleId == search.Number)));
        }

        var recordsFiltered = await query.CountAsync();
        var rows = await query
            .OrderByDescending(item => item.Date)
            .ThenByDescending(item => item.Id)
            .Skip(request.Start)
            .Take(request.Length)
            .Select(item => new
            {
                item.Date,
                item.DirectSaleId,
                Products = item.Items.Select(detail => new { detail.ProductName, detail.Quantity }).ToList(),
                item.RefundMethod,
                item.Total,
                User = item.User != null ? item.User.FullName : null,
                item.Reason
            })
            .ToListAsync();

        return Json(new
        {
            draw = request.Draw,
            recordsTotal,
            recordsFiltered,
            data = rows.Select(item => new
            {
                date = item.Date.ToString("dd/MM/yyyy HH:mm"),
                sale = $"#{item.DirectSaleId}",
                products = string.Join(", ", item.Products.Select(detail =>
                    $"{detail.ProductName} x{DisplayFormatting.Quantity(detail.Quantity)}")),
                refundMethod = item.RefundMethod switch
                {
                    PaymentMethod.Efectivo => "Efectivo",
                    PaymentMethod.Transferencia => "Transferencia",
                    PaymentMethod.CuentaPersonal => "Ajuste de cuenta",
                    _ => "-"
                },
                item.Total,
                user = item.User ?? "Sin usuario",
                reason = item.Reason ?? "-"
            })
        });
    }

    [HttpGet]
    public async Task<IActionResult> GetPayments(int id)
    {
        var request = DataTableRequest.From(Request);
        var query = _db.PersonalAccountPayments
            .AsNoTracking()
            .Where(payment => payment.PersonalAccountId == id);
        var recordsTotal = await query.CountAsync();

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = DataTableSearchTerm.Create(request.Search);
            var date = search.Date;
            var matchesCash = search.MatchesLabel("Efectivo");
            var matchesTransfer = search.MatchesLabel("Transferencia");

            query = query.Where(payment =>
                (payment.Notes != null && EF.Functions.ILike(payment.Notes, search.Pattern)) ||
                (payment.User != null && EF.Functions.ILike(payment.User.FullName, search.Pattern)) ||
                (search.HasNumber && payment.Amount == search.Number) ||
                (date != null &&
                    payment.Date.Day == date.Day &&
                    payment.Date.Month == date.Month &&
                    (!date.Year.HasValue || payment.Date.Year == date.Year.Value) &&
                    (!date.Hour.HasValue || payment.Date.Hour == date.Hour.Value) &&
                    (!date.Minute.HasValue || payment.Date.Minute == date.Minute.Value)) ||
                (matchesCash && payment.PaymentMethod == PaymentMethod.Efectivo) ||
                (matchesTransfer && payment.PaymentMethod == PaymentMethod.Transferencia));
        }

        var recordsFiltered = await query.CountAsync();

        query = request.OrderColumn switch
        {
            0 => request.IsAscending
                ? query.OrderBy(payment => payment.Date)
                : query.OrderByDescending(payment => payment.Date),
            1 => request.IsAscending
                ? query.OrderBy(payment => payment.PaymentMethod)
                : query.OrderByDescending(payment => payment.PaymentMethod),
            2 => request.IsAscending
                ? query.OrderBy(payment => payment.Amount)
                : query.OrderByDescending(payment => payment.Amount),
            3 => request.IsAscending
                ? query.OrderBy(payment => payment.User!.FullName)
                : query.OrderByDescending(payment => payment.User!.FullName),
            4 => request.IsAscending
                ? query.OrderBy(payment => payment.Notes)
                : query.OrderByDescending(payment => payment.Notes),
            _ => query.OrderByDescending(payment => payment.Date)
        };

        var payments = await query
            .Skip(request.Start)
            .Take(request.Length)
            .Select(payment => new
            {
                payment.Id,
                payment.Date,
                payment.PaymentMethod,
                payment.Amount,
                User = payment.User != null ? payment.User.FullName : null,
                payment.Notes,
                payment.IsVoided,
                payment.VoidReason,
                VoidedBy = payment.VoidedByUser != null ? payment.VoidedByUser.FullName : null,
                payment.ReplacesPaymentId
            })
            .ToListAsync();

        var data = payments.Select(payment => new
        {
            date = payment.Date.ToString("dd/MM/yyyy HH:mm"),
            paymentMethod = payment.PaymentMethod == PaymentMethod.Transferencia
                ? "Transferencia"
                : "Efectivo",
            payment.Amount,
            user = string.IsNullOrWhiteSpace(payment.User) ? "Sin usuario" : payment.User,
            notes = string.IsNullOrWhiteSpace(payment.Notes) ? "-" : payment.Notes,
            status = payment.IsVoided ? "Anulado" : payment.ReplacesPaymentId.HasValue ? "Corregido" : "Vigente",
            statusClass = payment.IsVoided ? "status-inactive" : "status-active",
            payment.Id,
            payment.IsVoided,
            voidReason = payment.IsVoided
                ? $"{payment.VoidReason ?? "Sin motivo"} · {payment.VoidedBy ?? "Sin usuario"}"
                : null,
            canManage = User.IsInRole(SD.Role_Admin) && !payment.IsVoided
        });

        return Json(new
        {
            draw = request.Draw,
            recordsTotal,
            recordsFiltered,
            data
        });
    }

    private async Task<Dictionary<int, DebtSummary>> GetDebtSummariesAsync(IEnumerable<int> accountIds)
    {
        var ids = accountIds.Distinct().ToList();
        return await AccountLedger.Accounts(_db).Where(a => ids.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => new DebtSummary(a.DebtValue, a.CreditValue, a.DebtSinceValue));
    }

    private async Task<Dictionary<int, SaleBalance>> GetSaleBalancesAsync(int accountId) =>
        await AccountLedger.Sales(_db).Where(s => s.AccountId == accountId)
            .ToDictionaryAsync(s => s.Id, s => new SaleBalance(s.Total, s.AmountPaid));

    private static (string Text, string ClassName) GetSaleStatus(SaleBalance? balance)
    {
        if (balance is null || balance.AmountPaid <= 0)
        {
            return ("Pendiente", "status-inactive");
        }

        return balance.AmountPaid >= balance.Total
            ? ("Saldada", "status-active")
            : ("Pago parcial", "status-warning");
    }

    private sealed record DebtSummary(decimal Amount, decimal Credit, DateTime? Since)
    {
        public static DebtSummary Empty { get; } = new(0m, 0m, null);
    }

    private sealed record SaleBalance(decimal Total, decimal AmountPaid);
}
