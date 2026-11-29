using System.ComponentModel.DataAnnotations;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.Apkg.Models.UserApiKeysViewModels;

public class UserApiKeysEditViewModel : UiStackLayoutViewModel
{
    public int Id { get; set; }
    public string KeyPrefix { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public long TotalUses { get; set; }

    [Required]
    [MaxLength(100)]
    [Display(Name = "Friendly Name")]
    public string Name { get; set; } = string.Empty;

    [Required]
    [Display(Name = "Expiration Time")]
    public DateTime? ExpiresAt { get; set; }
}
