// Compile with the three policy sources from each revision. See README.md.
using System.Globalization;
using LoadingCache.Policy;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int capacity = int.Parse(args[1], CultureInfo.InvariantCulture);
int trials = int.Parse(args[2], CultureInfo.InvariantCulture);
Console.WriteLine("case,capacity,seed,requests,hits,evictions,final,checksum,window,distance");
foreach (string path in Directory.GetFiles(args[0], "*.txt").Order())
{
    var label = Path.GetFileNameWithoutExtension(path);
    var ids = new Dictionary<int, int>();
    int[] requests = File.ReadLines(path)
        .Select(line =>
        {
            int key = int.Parse(line, CultureInfo.InvariantCulture);
            if (!ids.TryGetValue(key, out int id))
                ids.Add(key, id = ids.Count);
            return id;
        })
        .ToArray();
    for (int trial = 1; trial <= trials; trial++)
    {
        uint seed = unchecked(419u + (uint)trial * 0x9e3779b9);
        var policy = new WindowTinyLfuPolicy<int>(
            capacity,
            seed: seed,
            maximumCount: capacity,
            lazySketch: true,
            unitWeight: true
        );
        var map = new PolicyNode<int>?[ids.Count];
        long hits = 0;
        long evictions = 0;
        long checksum = 0;
        long window = policy.WindowMaximum;
        long distance = 0;
        void Remove(PolicyNode<int> victim)
        {
            if (victim.IsAlive || map[victim.Value] != victim)
                throw new InvalidOperationException("Invalid eviction.");
            map[victim.Value] = null;
            evictions++;
        }
        foreach (int key in requests)
        {
            checksum += key;
            if (map[key] is { } current)
            {
                if (
                    !current.IsAlive
                    || (policy.IsSketchInitialized && !policy.RecordAccess(current))
                )
                    throw new InvalidOperationException("Stale hit.");
                hits++;
            }
            else
            {
                var next = new PolicyNode<int>.Standalone(key, 1, (uint)key);
                map[key] = next;
                if (policy.CanFill(1))
                    policy.FillOne(next);
                else if (policy.CanAdmitUnit)
                    Remove(policy.AdmitOne(next));
                else
                    foreach (var victim in policy.Add(next))
                        Remove(victim);
            }
            if (policy.MaintenanceDue)
                foreach (var victim in policy.Maintain())
                    Remove(victim);
            if (policy.ResidentCount > capacity)
                throw new InvalidOperationException("Capacity exceeded.");
            distance += Math.Abs(policy.WindowMaximum - window);
            window = policy.WindowMaximum;
        }
        policy.AssertInvariants();
        int count = policy.ResidentCount;
        if (
            map.Count(node => node != null) != count
            || evictions + count + hits != requests.LongLength
        )
            throw new InvalidOperationException("Accounting mismatch.");
        Console.WriteLine(
            $"{label},{capacity},{seed},{requests.Length},{hits},{evictions},{count},{checksum},{window},{distance}"
        );
    }
}
