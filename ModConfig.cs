
namespace HeavyBatchProduction;

public sealed class ModConfig
{
    // 1.0 = waktu normal; 0.5 = setengah waktu normal.
    public double ProcessingTimeMultiplier { get; set; } = 0.5;

    // Durasi minimum proses dalam menit game.
    public int MinimumProcessingMinutes { get; set; } = 10;
}
