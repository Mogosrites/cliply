using System.Text.RegularExpressions;

namespace Cliply.Core.Diagnostics;

/// <summary>
/// Removes the Windows user name – also inside paths such as the clips folder – from text that is meant to be
/// passed on (the "copy diagnostics" button), so it does not reveal who you are.
/// </summary>
public static class Anonymizer
{
    public static string Apply(string text)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3)
        {
            text = text.Replace(profile.Replace("\\", "\\\\"), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase); // JSON
            text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        string user = Environment.UserName;
        if (user.Length >= 3) text = Regex.Replace(text, Regex.Escape(user), "<user>", RegexOptions.IgnoreCase);
        return text;
    }
}
