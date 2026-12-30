namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 預載順序：先目前這張，再依距離由近到遠；距離相同時先清單前面，其餘再依清單順序補齊。
/// </summary>
public static class ResidentLoadOrder
{
    public static int[] Build(int count, int currentIndex)
    {
        if (count <= 0)
            return [];

        currentIndex = Math.Clamp(currentIndex, 0, count - 1);
        var order = new int[count];
        var seen = new bool[count];
        int written = 0;

        void Add(int index)
        {
            if ((uint)index >= (uint)count || seen[index])
                return;
            seen[index] = true;
            order[written++] = index;
        }

        Add(currentIndex);
        for (int distance = 1; distance < count; distance++)
        {
            Add(currentIndex - distance);
            Add(currentIndex + distance);
        }

        for (int i = 0; i < count; i++)
            Add(i);

        return order;
    }
}
