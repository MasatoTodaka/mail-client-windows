namespace MailClient.Core.Models;

public sealed record Contact(string Address, string Name)
{
    public string Label => Name.Length == 0 || Name.Equals(Address, StringComparison.OrdinalIgnoreCase) ? Address : $"{Name}  <{Address}>";
}
