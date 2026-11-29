using System.ComponentModel.DataAnnotations;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.Apkg.Models.UserApiKeysViewModels;

public class UserApiKeysCreateViewModel : UiStackLayoutViewModel
{
    public const int MaxExpirationDays = 36500;

    [Required]
    [MaxLength(100)]
    [Display(Name = "Friendly Name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// How many days until the key expires (1 day to 100 years).
    /// </summary>
    [Range(1, MaxExpirationDays)]
    [Display(Name = "Expiration")]
    public int ExpirationDays { get; set; } = 365;
}
