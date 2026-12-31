namespace Celvi.Core.Text;

public readonly record struct ScanResult(Token Token, int NextPosition)
{
	public bool IsUnterminated { get; init; }
	
	public static ScanResult EndOfFile(ISource source) => new(Token.EndOfFile(source, source.Length), -1);
}