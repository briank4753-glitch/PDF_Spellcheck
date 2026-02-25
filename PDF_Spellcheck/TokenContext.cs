namespace PDF_Spellcheck
{
    /// <summary>
    /// Token Variable Contract (v12.4 architecture)
    /// These values must NEVER be mutated after creation.
    /// </summary>
    public sealed class TokenContext
    {
        public string Word { get; }
        public string Norm { get; }
        public int Page { get; }

        public TokenContext(string word, string norm, int page)
        {
            Word = word;
            Norm = norm;
            Page = page;
        }
    }
}
