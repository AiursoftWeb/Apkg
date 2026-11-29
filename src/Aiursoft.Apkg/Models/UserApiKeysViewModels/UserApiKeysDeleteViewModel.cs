using Aiursoft.Apkg.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.Apkg.Models.UserApiKeysViewModels;

public class UserApiKeysDeleteViewModel : UiStackLayoutViewModel
{
    public required UserApiKey Key { get; set; }
}
