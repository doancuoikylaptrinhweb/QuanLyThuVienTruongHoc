using System.Runtime.InteropServices;

namespace LibraryManagement.Helpers
{
    public static class VectorHelper
    {
        // Đưa vector về độ dài 1 để cosine similarity = tích vô hướng
        public static float[] Normalize(float[] v)
        {
            double sum = 0;
            foreach (var x in v) sum += x * x;
            double norm = Math.Sqrt(sum);
            if (norm == 0) return v;

            var result = new float[v.Length];
            for (int i = 0; i < v.Length; i++) result[i] = (float)(v[i] / norm);
            return result;
        }

        public static float Dot(float[] a, float[] b)
        {
            float sum = 0;
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++) sum += a[i] * b[i];
            return sum;
        }

        public static byte[] ToBytes(float[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();

        public static float[] ToFloats(byte[] bytes) => MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray();
    }
}
