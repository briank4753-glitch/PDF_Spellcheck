using System;

namespace PDF_Spellcheck
{
    public static partial class SpellcheckPdfV124
    {
        private static void RunSemanticStage(
            PipelineToken token,
            SpellcheckResult result,
            HashSet<string> knownTypos)
        {
            if (ShouldTraceMiss(token.SemanticNorm))
            {
                TraceCSV("PIPELINE", "pre_semantic", token.SemanticNorm, "", $"page={token.PageNo}");
            }

            var tokenCtx = new TokenContext(token.Raw, token.SemanticNorm, token.PageNo);
            token.SemanticClass = ClassifyTokenSemantic(tokenCtx);

            if (token.SemanticClass == null)
                token.SemanticClass = "unknown_semantic";

            if (knownTypos.Contains(token.SemanticNorm))
                Trace($"KNOWN_TYPO_SEEN '{token.SemanticNorm}' semantic='{token.SemanticClass}'");

            if (token.DocRegion == DocumentRegion.Body &&
                !MASTER_VOCAB_CACHE.Contains(token.SemanticNorm) &&
                token.SemanticNorm.All(char.IsLetter) &&
                token.SemanticClass == "connector_schema_chain")
            {
                token.SemanticClass = "unknown_semantic";
                Trace($"LEXICAL_OVERRIDE '{token.SemanticNorm}' connector_schema_chain→unknown_semantic");
            }

            if (IsFullyStructuralChain(token.SemanticNorm))
                token.SemanticClass = "structural_layout_chain";
            else if (LooksLikeNumericSuffixIdentifier(token.SemanticNorm))
                token.SemanticClass = "numeric_suffix_identifier";

            result.SemanticTelemetry[token.SemanticNorm] = token.SemanticClass;
        }
    }
}
