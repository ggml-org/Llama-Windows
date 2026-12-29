namespace LlamaApp.Llama
{
    /// <summary>
    /// Estimates the total memory a model needs at a given context length:
    /// the on-disk model size (weights, already known) plus the KV cache the
    /// context will occupy. Pure functions over <see cref="GgufContextInfo"/>
    /// so the rules stay unit-testable and the View never derives memory
    /// itself.
    ///
    /// <para>The KV cache holds one K and one V tensor per layer, sized
    /// <c>tokens × kv-width</c>, stored as f16 (2 bytes) by default. The
    /// kv-width is <c>head_count_kv × key_length</c> for GQA models when those
    /// fields are present, falling back to the full embedding length (a safe
    /// over-estimate for MHA models). When the header lists the KV heads per
    /// layer, the layers are summed instead: attention-free layers hold no KV
    /// cache and sliding-window layers stop growing at their window.</para>
    /// </summary>
    public static class ContextMemoryEstimate
    {
        /// <summary>Bytes per KV element — llama.cpp's default KV cache type is f16.</summary>
        private const int BytesPerKvElement = 2;

        /// <summary>K and V — two tensors per layer.</summary>
        private const int KvTensors = 2;

        /// <summary>llama-server's default slot count — each slot keeps its own sliding window.</summary>
        private const int ServerSlots = 4;

        /// <summary>llama.cpp's default physical batch, held on top of the sliding windows.</summary>
        private const int BatchTokens = 512;

        /// <summary>
        /// The per-token KV cache size in bytes across all layers:
        /// <c>block_count × kv-width × 2 (K+V) × 2 (f16)</c>.
        /// </summary>
        public static long EstimateKvCacheBytes(int contextTokens, GgufContextInfo info)
        {
            if (info.HeadCountKvPerLayer is { } kvHeads)
                return PerLayerKvElements(contextTokens, info, kvHeads) * KvTensors * BytesPerKvElement;

            var kvWidth = KvWidth(info);
            return (long)contextTokens * info.BlockCount * kvWidth * KvTensors * BytesPerKvElement;
        }

        /// <summary>
        /// Estimated total memory: model weights + the context's KV cache.
        /// </summary>
        public static long EstimateTotalBytes(long modelSizeBytes, int contextTokens, GgufContextInfo info)
            => modelSizeBytes + EstimateKvCacheBytes(contextTokens, info);

        /// <summary>
        /// The KV width per layer: <c>head_count_kv × key_length</c> when the
        /// attention metadata is present (GQA), derived from head_count when
        /// only the key length is missing, else the embedding length.
        /// </summary>
        private static int KvWidth(GgufContextInfo info)
        {
            var headDim = HeadDim(info);
            return info.HeadCountKv is > 0 && headDim > 0
                ? info.HeadCountKv.Value * headDim
                : info.EmbeddingLength;
        }

        private static int HeadDim(GgufContextInfo info)
            => info.KeyLength
               ?? (info.HeadCount is > 0 ? info.EmbeddingLength / info.HeadCount.Value : 0);

        /// <summary>
        /// <c>tokens × kv-width</c> summed over the layers that have KV heads,
        /// with the tokens of a sliding-window layer capped at what llama.cpp
        /// allocates for it.
        /// </summary>
        private static long PerLayerKvElements(
            int contextTokens, GgufContextInfo info, IReadOnlyList<int> kvHeads)
        {
            var headDim = HeadDim(info);
            var slidingTokens = info.SlidingWindow is > 0
                ? Math.Min(contextTokens, (long)info.SlidingWindow.Value * ServerSlots + BatchTokens)
                : contextTokens;

            long elements = 0;
            for (var i = 0; i < kvHeads.Count; i++)
            {
                if (kvHeads[i] <= 0) continue; // no attention in this layer
                var slides = info.SlidingWindowLayers is { } layers && i < layers.Count && layers[i];
                var dim = slides ? info.SlidingKeyLength ?? headDim : headDim;
                long width = dim > 0 ? (long)kvHeads[i] * dim : info.EmbeddingLength;
                elements += (slides ? slidingTokens : contextTokens) * width;
            }
            return elements;
        }
    }
}
