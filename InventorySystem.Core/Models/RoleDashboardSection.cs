using System.ComponentModel.DataAnnotations;
namespace InventorySystem.Core.Models;

// One row per dashboard section a role may see. A role that has any row has been set up by the SuperAdmin;
// the "*" row only marks that, so a role saved with no sections shows none (see DashboardSections).
public class RoleDashboardSection
{
    public int Id { get; set; }
    public int RoleId { get; set; }
    [Required, MaxLength(40)] public string SectionCode { get; set; } = "";
}
