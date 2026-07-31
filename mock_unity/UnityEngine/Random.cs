namespace UnityEngine
{
    public static class Random
    {
        public static float Range(float minInclusive, float maxInclusive)
        {
            return minInclusive;
        }

        public static int Range(int minInclusive, int maxExclusive)
        {
            return minInclusive;
        }
    }

    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }

    public class GameObject
    {
    }
}
