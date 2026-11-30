namespace Cinema.Infrastructure.Persistence.Seed;

internal static class SeedHash
{
    public static int Of(int a, int b, int salt)
    {
        unchecked
        {
            var h = 2166136261u;
            h = (h ^ (uint)a) * 16777619u;
            h = (h ^ (uint)b) * 16777619u;
            h = (h ^ (uint)salt) * 16777619u;
            h ^= h >> 15;
            h *= 2246822519u;
            h ^= h >> 13;
            return (int)(h & 0x7FFFFFFF);
        }
    }
}
