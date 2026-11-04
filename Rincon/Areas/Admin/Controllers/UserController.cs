using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Rincon.DataAccess.Data;
using Rincon.Infrastructure;
using Rincon.Models;
using Rincon.Models.ViewModels;
using Rincon.Utilities;
using System.Text.RegularExpressions;


namespace Rincon.Areas.Admin.Controllers
{
    [Area("Admin")]
    [Authorize(Roles = SD.Role_Admin)]
    public class UsersController : Controller
    {
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly ApplicationDbContext _db;

        public UsersController(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            ApplicationDbContext db)
        {
            _userManager = userManager;
            _roleManager = roleManager;
            _db = db;
        }

        public IActionResult Index()
        {
            return View();
        }

        public IActionResult Upsert(string? id)
        {
            var roles = GetRoleList();

            var vm = new UserVM
            {
                RoleList = roles
            };

            if (string.IsNullOrEmpty(id))
            {
                return View(vm);
            }

            var user = _userManager.Users.FirstOrDefault(u => u.Id == id);

            if (user == null)
            {
                return NotFound();
            }

            var userRoles = _userManager.GetRolesAsync(user).GetAwaiter().GetResult();

            if (userRoles.Contains(SD.Role_God))
            {
                return NotFound();
            }

            vm.Id = user.Id;
            vm.FullName = user.FullName;
            vm.Email = user.Email ?? string.Empty;
            vm.DNI = user.DNI;
            vm.PhoneNumber = user.PhoneNumber;
            vm.Address = user.Address;
            vm.Role = userRoles.FirstOrDefault() ?? SD.Role_Employee;
            vm.RoleList = roles;
            SetPasswordProtection(vm, user, userRoles);

            return View(vm);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Upsert(UserVM vm)
        {
            vm.RoleList = GetRoleList();
            vm.Email = NormalizeEmail(vm.Email);
            vm.DNI = NormalizeDni(vm.DNI);
            if (vm.Role != SD.Role_Admin && vm.Role != SD.Role_Employee)
                ModelState.AddModelError(nameof(vm.Role), "Seleccione un rol permitido.");
            if (string.IsNullOrEmpty(vm.Id) && string.IsNullOrWhiteSpace(vm.NewPassword))
                ModelState.AddModelError(nameof(vm.NewPassword), "Ingrese una contraseña inicial.");

            if (!IsNumericDni(vm.DNI))
            {
                ModelState.AddModelError(nameof(vm.DNI), "El DNI solo puede contener números, sin puntos ni caracteres especiales.");
            }

            if (string.IsNullOrEmpty(vm.Id) && !string.IsNullOrWhiteSpace(vm.DNI) &&
                await _db.Users.AsNoTracking().AnyAsync(user => user.DNI == vm.DNI))
            {
                ModelState.AddModelError(nameof(vm.DNI), "Ya existe un usuario con ese DNI.");
            }

            if (!ModelState.IsValid)
            {
                return View(vm);
            }

            await using var transaction = await _db.Database.BeginTransactionAsync();

            if (string.IsNullOrEmpty(vm.Id))
            {
                var email = vm.Email;
                var dni = vm.DNI;

                var user = new ApplicationUser
                {
                    UserName = email,
                    Email = email,
                    FullName = vm.FullName,
                    DNI = dni,
                    PhoneNumber = vm.PhoneNumber,
                    Address = vm.Address,
                    Date = DateTime.Now,
                    IsActive = true,
                    EmailConfirmed = true
                };

                string defaultPassword = vm.NewPassword!;

                var result = await _userManager.CreateAsync(user, defaultPassword);

                if (!result.Succeeded)
                {
                    AddIdentityErrors(result);

                    return View(vm);
                }

                var roleResult = await _userManager.AddToRoleAsync(user, vm.Role);
                if (!roleResult.Succeeded) { AddIdentityErrors(roleResult); return View(vm); }
                await transaction.CommitAsync();

                TempData["success"] = "Usuario creado correctamente";
                return RedirectToAction(nameof(Index));
            }
            else
            {
                var user = await _userManager.FindByIdAsync(vm.Id);

                if (user == null)
                {
                    return NotFound();
                }

                var oldRoles = await _userManager.GetRolesAsync(user);

                if (oldRoles.Contains(SD.Role_God))
                {
                    return NotFound();
                }

                SetPasswordProtection(vm, user, oldRoles);

                if (!vm.CanChangePassword && !string.IsNullOrWhiteSpace(vm.NewPassword))
                {
                    ModelState.AddModelError("NewPassword", vm.PasswordProtectionMessage ?? "No podés cambiar la contraseña de este usuario.");
                    return View(vm);
                }

                user.UserName = vm.Email;
                user.Email = vm.Email;
                user.FullName = vm.FullName;
                user.DNI = vm.DNI;
                user.PhoneNumber = vm.PhoneNumber;
                user.Address = vm.Address;

                var result = await _userManager.UpdateAsync(user);

                if (!result.Succeeded)
                {
                    AddIdentityErrors(result);

                    return View(vm);
                }

                var removeResult = await _userManager.RemoveFromRolesAsync(user, oldRoles);
                if (!removeResult.Succeeded) { AddIdentityErrors(removeResult); return View(vm); }
                var addResult = await _userManager.AddToRoleAsync(user, vm.Role);
                if (!addResult.Succeeded) { AddIdentityErrors(addResult); return View(vm); }
                var stampResult = await _userManager.UpdateSecurityStampAsync(user);
                if (!stampResult.Succeeded) { AddIdentityErrors(stampResult); return View(vm); }

                if (!string.IsNullOrWhiteSpace(vm.NewPassword))
                {
                    var token = await _userManager.GeneratePasswordResetTokenAsync(user);
                    var passwordResult = await _userManager.ResetPasswordAsync(user, token, vm.NewPassword);

                    if (!passwordResult.Succeeded)
                    {
                        AddIdentityErrors(passwordResult);

                        return View(vm);
                    }
                }

                await transaction.CommitAsync();
                TempData["success"] = "Usuario actualizado correctamente";
                return RedirectToAction(nameof(Index));
            }
        }

        [HttpGet]
        public IActionResult GetAll()
        {
            var request = DataTableRequest.From(Request);
            var currentUserId = _userManager.GetUserId(User);

            var query =
                from user in _db.Users.AsNoTracking()
                join userRole in _db.UserRoles.AsNoTracking()
                    on user.Id equals userRole.UserId into userRoles
                from userRole in userRoles.DefaultIfEmpty()
                join role in _db.Roles.AsNoTracking()
                    on userRole.RoleId equals role.Id into roles
                from role in roles.DefaultIfEmpty()
                where !_db.UserRoles.AsNoTracking().Any(godUserRole =>
                    godUserRole.UserId == user.Id &&
                    _db.Roles.AsNoTracking().Any(godRole =>
                        godRole.Id == godUserRole.RoleId &&
                        godRole.Name == SD.Role_God))
                select new
                {
                    id = user.Id,
                    fullName = user.FullName,
                    email = user.Email,
                    dni = user.DNI,
                    phoneNumber = user.PhoneNumber,
                    role = role != null && role.Name != null ? role.Name : "Sin rol",
                    isActive = user.IsActive,
                    canToggleStatus = user.Id != currentUserId
                        && (role == null || (role.Name != SD.Role_Admin && role.Name != SD.Role_God)),
                    statusProtectionReason = user.Id == currentUserId
                        ? "No podés bloquear tu propio usuario"
                        : role != null && (role.Name == SD.Role_Admin || role.Name == SD.Role_God)
                            ? "Los administradores no se bloquean desde el sistema"
                            : string.Empty
                };

            var recordsTotal = query.Count();

            if (!string.IsNullOrWhiteSpace(request.Search))
            {
                var searchPattern = $"%{request.Search}%";

                query = query.Where(u =>
                    EF.Functions.ILike(u.fullName, searchPattern) ||
                    (u.email != null && EF.Functions.ILike(u.email, searchPattern)) ||
                    EF.Functions.ILike(u.dni, searchPattern) ||
                    (u.phoneNumber != null && EF.Functions.ILike(u.phoneNumber, searchPattern)) ||
                    EF.Functions.ILike(u.role, searchPattern));
            }

            var recordsFiltered = query.Count();

            query = request.OrderColumn switch
            {
                0 => request.IsAscending ? query.OrderBy(u => u.fullName) : query.OrderByDescending(u => u.fullName),
                1 => request.IsAscending ? query.OrderBy(u => u.email) : query.OrderByDescending(u => u.email),
                2 => request.IsAscending ? query.OrderBy(u => u.dni) : query.OrderByDescending(u => u.dni),
                3 => request.IsAscending ? query.OrderBy(u => u.phoneNumber) : query.OrderByDescending(u => u.phoneNumber),
                4 => request.IsAscending ? query.OrderBy(u => u.role) : query.OrderByDescending(u => u.role),
                5 => request.IsAscending ? query.OrderBy(u => u.isActive) : query.OrderByDescending(u => u.isActive),
                _ => query.OrderBy(u => u.fullName)
            };

            var users = query
                .Skip(request.Start)
                .Take(request.Length)
                .ToList();

            return Json(new
            {
                draw = request.Draw,
                recordsTotal,
                recordsFiltered,
                data = users
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleStatus(string id)
        {
            var user = await _userManager.FindByIdAsync(id);

            if (user == null)
            {
                return Json(new { success = false, message = "Usuario no encontrado" });
            }

            if (user.Id == _userManager.GetUserId(User))
            {
                return Json(new
                {
                    success = false,
                    message = "No podés bloquear tu propio usuario administrador."
                });
            }

            if (await _userManager.IsInRoleAsync(user, SD.Role_Admin) || await _userManager.IsInRoleAsync(user, SD.Role_God))
            {
                return Json(new
                {
                    success = false,
                    message = "No se puede bloquear a otro administrador desde el sistema. Para dar de baja un administrador, comunicate con el dueño del sistema."
                });
            }

            user.IsActive = !user.IsActive;
            user.SecurityStamp = Guid.NewGuid().ToString();

            if (user.IsActive)
            {
                user.LockoutEnd = null;
            }
            else
            {
                user.LockoutEnd = DateTimeOffset.MaxValue;
            }

            var result = await _userManager.UpdateAsync(user);

            if (!result.Succeeded)
            {
                return Json(new { success = false, message = "No se pudo actualizar el estado del usuario" });
            }

            return Json(new
            {
                success = true,
                message = user.IsActive ? "Usuario activado correctamente" : "Usuario bloqueado correctamente"
            });
        }

        private IEnumerable<SelectListItem> GetRoleList()
        {
            return _roleManager.Roles
                .Select(r => r.Name)
                .AsEnumerable()
                .Where(roleName => !string.IsNullOrWhiteSpace(roleName) && roleName != SD.Role_God)
                .Select(roleName => new SelectListItem
                {
                    Text = GetRoleDisplayName(roleName),
                    Value = roleName
                })
                .ToList();
        }

        private string GetRoleDisplayName(string? roleName)
        {
            return roleName switch
            {
                SD.Role_Admin => "Administrador",
                SD.Role_Employee => "Empleado",
                SD.Role_God => "Dios",
                _ => roleName ?? "Sin rol"
            };
        }

        private void SetPasswordProtection(UserVM vm, ApplicationUser user, IEnumerable<string> userRoles)
        {
            var currentUserId = _userManager.GetUserId(User);
            var isAnotherAdmin = user.Id != currentUserId && userRoles.Contains(SD.Role_Admin);
            var isGodUser = userRoles.Contains(SD.Role_God);

            vm.CanChangePassword = !isGodUser && !isAnotherAdmin;
            vm.PasswordProtectionMessage = isGodUser
                ? "Este usuario no se administra desde la pantalla de usuarios."
                : isAnotherAdmin
                ? "No podés cambiar la contraseña de otro administrador. Si un administrador debe darse de baja o recuperar acceso, comunicate con el dueño del sistema."
                : null;
        }

        private void AddIdentityErrors(IdentityResult result)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError("", GetIdentityErrorMessage(error));
            }
        }

        private static string GetIdentityErrorMessage(IdentityError error)
        {
            return error.Code switch
            {
                nameof(IdentityErrorDescriber.PasswordRequiresNonAlphanumeric) => "La contraseña debe tener al menos un carácter especial, por ejemplo !, @ o #.",
                nameof(IdentityErrorDescriber.PasswordRequiresLower) => "La contraseña debe tener al menos una letra minúscula.",
                nameof(IdentityErrorDescriber.PasswordRequiresUpper) => "La contraseña debe tener al menos una letra mayúscula.",
                nameof(IdentityErrorDescriber.PasswordRequiresDigit) => "La contraseña debe tener al menos un número.",
                nameof(IdentityErrorDescriber.PasswordTooShort) => "La contraseña es demasiado corta.",
                nameof(IdentityErrorDescriber.PasswordRequiresUniqueChars) => "La contraseña debe tener más caracteres diferentes.",
                nameof(IdentityErrorDescriber.DuplicateUserName) => "Ya existe un usuario con ese email.",
                nameof(IdentityErrorDescriber.DuplicateEmail) => "Ya existe un usuario con ese email.",
                nameof(IdentityErrorDescriber.InvalidEmail) => "El email ingresado no es válido.",
                nameof(IdentityErrorDescriber.InvalidUserName) => "El email ingresado no es válido como nombre de usuario.",
                _ => error.Description
            };
        }

        private static string NormalizeEmail(string? email)
        {
            return Regex.Replace(email ?? string.Empty, @"\s+", string.Empty).ToLowerInvariant();
        }

        private static string NormalizeDni(string? value)
        {
            return Regex.Replace(value ?? string.Empty, @"\s+", string.Empty);
        }

        private static bool IsNumericDni(string? value)
        {
            return !string.IsNullOrWhiteSpace(value) && Regex.IsMatch(value, @"^\d+$");
        }
    }

}
