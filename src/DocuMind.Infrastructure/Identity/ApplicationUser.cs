using Microsoft.AspNetCore.Identity;

namespace DocuMind.Infrastructure.Identity;

public class ApplicationUser : IdentityUser<Guid>
{
    [PersonalData]
    public string? DisplayName { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
