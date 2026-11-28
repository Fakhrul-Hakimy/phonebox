namespace PhoneBox.Agent;

/// <summary>
/// Built-in prayer location directory: all 60 official Malaysia JAKIM zones (grouped by state/territory)
/// plus curated global countries and major cities, with approximate coordinates for offline calculation fallback.
/// </summary>
public static class PrayerCatalog
{
    public sealed record MalaysiaZone(string Code, string Region, string Name, double Lat, double Lon);
    public sealed record GlobalPlace(string Region, string Name, double Lat, double Lon, int Method);
    public sealed record RegionGroup(string Region, IReadOnlyList<PlaceItem> Places);
    public sealed record PlaceItem(string Id, string Label, double Lat, double Lon, int? Method = null);

    public static readonly IReadOnlyList<MalaysiaZone> MalaysiaZones =
    [
        // Johor
        new("JHR01", "Johor", "Pulau Aur dan Pulau Pemanggil", 2.450, 104.517),
        new("JHR02", "Johor", "Johor Bahru, Kota Tinggi, Mersing, Kulai", 1.493, 103.741),
        new("JHR03", "Johor", "Kluang, Pontian", 2.030, 103.318),
        new("JHR04", "Johor", "Batu Pahat, Muar, Segamat, Gemas Johor, Tangkak", 1.855, 102.932),

        // Kedah
        new("KDH01", "Kedah", "Kota Setar, Kubang Pasu, Pokok Sena", 6.121, 100.369),
        new("KDH02", "Kedah", "Kuala Muda, Yan, Pendang", 5.647, 100.488),
        new("KDH03", "Kedah", "Padang Terap, Sik", 6.250, 100.616),
        new("KDH04", "Kedah", "Baling", 5.676, 100.917),
        new("KDH05", "Kedah", "Bandar Baharu, Kulim", 5.365, 100.562),
        new("KDH06", "Kedah", "Langkawi", 6.350, 99.800),
        new("KDH07", "Kedah", "Puncak Gunung Jerai", 5.787, 100.434),

        // Kelantan
        new("KTN01", "Kelantan", "Bachok, Kota Bharu, Machang, Pasir Mas, Pasir Puteh, Tanah Merah, Tumpat, Kuala Krai, Mukim Chiku", 6.125, 102.238),
        new("KTN02", "Kelantan", "Gua Musang, Jeli, Jajahan Kecil Lojing", 4.884, 101.968),

        // Melaka
        new("MLK01", "Melaka", "Seluruh Negeri Melaka", 2.189, 102.250),

        // Negeri Sembilan
        new("NGS01", "Negeri Sembilan", "Tampin, Jempol", 2.470, 102.230),
        new("NGS02", "Negeri Sembilan", "Jelebu, Kuala Pilah, Rembau", 2.739, 102.248),
        new("NGS03", "Negeri Sembilan", "Port Dickson, Seremban", 2.725, 101.942),

        // Pahang
        new("PHG01", "Pahang", "Pulau Tioman", 2.815, 104.161),
        new("PHG02", "Pahang", "Kuantan, Pekan, Rompin, Muadzam Shah", 3.807, 103.326),
        new("PHG03", "Pahang", "Jerantut, Temerloh, Maran, Bera, Chenor, Jengka", 3.450, 102.417),
        new("PHG04", "Pahang", "Bentong, Lipis, Raub", 3.522, 101.908),
        new("PHG05", "Pahang", "Genting Sempah, Janda Baik, Bukit Tinggi", 3.350, 101.833),
        new("PHG06", "Pahang", "Cameron Highlands, Genting Highlands, Bukit Fraser", 4.472, 101.376),
        new("PHG07", "Pahang", "Zon Khas Daerah Rompin", 2.816, 103.483),

        // Perlis
        new("PLS01", "Perlis", "Kangar, Padang Besar, Arau", 6.441, 100.198),

        // Pulau Pinang
        new("PNG01", "Pulau Pinang", "Seluruh Negeri Pulau Pinang", 5.414, 100.329),

        // Perak
        new("PRK01", "Perak", "Tapah, Slim River, Tanjung Malim", 4.197, 101.262),
        new("PRK02", "Perak", "Kuala Kangsar, Sg. Siput, Ipoh, Batu Gajah, Kampar", 4.597, 101.090),
        new("PRK03", "Perak", "Lenggong, Pengkalan Hulu, Grik", 5.430, 101.132),
        new("PRK04", "Perak", "Temengor, Belum", 5.550, 101.333),
        new("PRK05", "Perak", "Kg Gajah, Teluk Intan, Bagan Datuk, Seri Iskandar, Beruas, Parit, Lumut, Sitiawan, Pulau Pangkor", 4.216, 100.699),
        new("PRK06", "Perak", "Selama, Taiping, Bagan Serai, Parit Buntar", 4.850, 100.733),
        new("PRK07", "Perak", "Bukit Larut", 4.862, 100.793),

        // Sabah
        new("SBH01", "Sabah", "Bahagian Sandakan Timur, Bukit Garam, Semawang, Temanggong, Tambisan, Bandar Sandakan, Sukau", 5.840, 118.117),
        new("SBH02", "Sabah", "Beluran, Telupid, Pinangah, Terusan, Kuamut, Bahagian Sandakan Barat", 5.889, 117.556),
        new("SBH03", "Sabah", "Lahad Datu, Silabukan, Kunak, Sahabat, Semporna, Tungku, Bahagian Tawau Timur", 5.026, 118.327),
        new("SBH04", "Sabah", "Bandar Tawau, Balong, Merotai, Kalabakan, Bahagian Tawau Barat", 4.245, 117.891),
        new("SBH05", "Sabah", "Kudat, Kota Marudu, Pitas, Pulau Banggi, Bahagian Kudat", 6.887, 116.846),
        new("SBH06", "Sabah", "Gunung Kinabalu", 6.075, 116.558),
        new("SBH07", "Sabah", "Kota Kinabalu, Ranau, Kota Belud, Tuaran, Penampang, Papar, Putatan, Bahagian Pantai Barat", 5.980, 116.073),
        new("SBH08", "Sabah", "Pensiangan, Keningau, Tambunan, Nabawan, Bahagian Pedalaman Atas", 5.337, 116.160),
        new("SBH09", "Sabah", "Beaufort, Kuala Penyu, Sipitang, Tenom, Long Pasia, Membakut, Weston, Bahagian Pedalaman Bawah", 5.347, 115.745),

        // Selangor
        new("SGR01", "Selangor", "Gombak, Petaling, Sepang, Hulu Langat, Hulu Selangor, Shah Alam", 3.073, 101.518),
        new("SGR02", "Selangor", "Kuala Selangor, Sabak Bernam", 3.350, 101.250),
        new("SGR03", "Selangor", "Klang, Kuala Langat", 3.044, 101.445),

        // Sarawak
        new("SWK01", "Sarawak", "Limbang, Lawas, Sundar, Trusan", 4.750, 115.000),
        new("SWK02", "Sarawak", "Miri, Niah, Bekenu, Sibuti, Marudi", 4.399, 113.991),
        new("SWK03", "Sarawak", "Pandan, Belaga, Suai, Tatau, Sebauh, Bintulu", 3.166, 113.033),
        new("SWK04", "Sarawak", "Sibu, Mukah, Dalat, Song, Igan, Oya, Balingian, Kanowit, Kapit", 2.287, 111.830),
        new("SWK05", "Sarawak", "Sarikei, Matu, Julau, Rajang, Daro, Bintangor, Belawai", 2.133, 111.517),
        new("SWK06", "Sarawak", "Lubok Antu, Sri Aman, Roban, Debak, Kabong, Lingga, Engkelili, Betong, Spaoh, Pusa, Saratok", 1.233, 111.466),
        new("SWK07", "Sarawak", "Serian, Simunjan, Samarahan, Sebuyau, Meludam", 1.167, 110.567),
        new("SWK08", "Sarawak", "Kuching, Bau, Lundu, Sematan", 1.553, 110.359),
        new("SWK09", "Sarawak", "Zon Khas Kampung Patarikan", 4.750, 115.200),

        // Terengganu
        new("TRG01", "Terengganu", "Kuala Terengganu, Marang, Kuala Nerus", 5.330, 103.140),
        new("TRG02", "Terengganu", "Besut, Setiu", 5.833, 102.550),
        new("TRG03", "Terengganu", "Hulu Terengganu", 5.067, 103.000),
        new("TRG04", "Terengganu", "Dungun, Kemaman", 4.750, 103.417),

        // Federal Territories
        new("WLY01", "W.P. Kuala Lumpur", "Kuala Lumpur, Putrajaya", 3.139, 101.687),
        new("WLY02", "W.P. Labuan", "Labuan", 5.283, 115.231),
    ];

    public static readonly IReadOnlyList<GlobalPlace> GlobalPlaces =
    [
        new("Saudi Arabia", "Mecca", 21.422, 39.826, 4),
        new("Saudi Arabia", "Medina", 24.467, 39.611, 4),
        new("Saudi Arabia", "Riyadh", 24.714, 46.675, 4),
        new("Saudi Arabia", "Jeddah", 21.486, 39.193, 4),
        new("Malaysia", "Kuala Lumpur", 3.139, 101.687, 17),
        new("Malaysia", "Johor Bahru", 1.493, 103.741, 17),
        new("Malaysia", "George Town", 5.414, 100.329, 17),
        new("Malaysia", "Kota Kinabalu", 5.980, 116.073, 17),
        new("Malaysia", "Kuching", 1.553, 110.359, 17),
        new("Indonesia", "Jakarta", -6.209, 106.846, 20),
        new("Indonesia", "Surabaya", -7.257, 112.752, 20),
        new("Indonesia", "Bandung", -6.917, 107.619, 20),
        new("Indonesia", "Medan", 3.595, 98.672, 20),
        new("Indonesia", "Makassar", -5.148, 119.433, 20),
        new("Singapore", "Singapore", 1.352, 103.820, 11),
        new("Brunei", "Bandar Seri Begawan", 4.903, 114.940, 11),
        new("Turkey", "Istanbul", 41.008, 28.978, 13),
        new("Turkey", "Ankara", 39.933, 32.860, 13),
        new("Turkey", "Izmir", 38.424, 27.143, 13),
        new("United Arab Emirates", "Dubai", 25.205, 55.271, 16),
        new("United Arab Emirates", "Abu Dhabi", 24.454, 54.377, 16),
        new("Qatar", "Doha", 25.285, 51.531, 10),
        new("Kuwait", "Kuwait City", 29.376, 47.977, 9),
        new("Egypt", "Cairo", 30.044, 31.236, 5),
        new("Egypt", "Alexandria", 31.200, 29.919, 5),
        new("Pakistan", "Karachi", 24.861, 67.001, 1),
        new("Pakistan", "Lahore", 31.520, 74.359, 1),
        new("Pakistan", "Islamabad", 33.684, 73.048, 1),
        new("India", "New Delhi", 28.614, 77.209, 1),
        new("India", "Mumbai", 19.076, 72.878, 1),
        new("India", "Hyderabad", 17.385, 78.487, 1),
        new("Bangladesh", "Dhaka", 23.810, 90.413, 1),
        new("Morocco", "Casablanca", 33.573, -7.590, 21),
        new("Morocco", "Rabat", 34.021, -6.842, 21),
        new("United Kingdom", "London", 51.507, -0.128, 3),
        new("United Kingdom", "Birmingham", 52.486, -1.890, 3),
        new("United Kingdom", "Manchester", 53.481, -2.243, 3),
        new("United States", "New York", 40.713, -74.006, 2),
        new("United States", "Los Angeles", 34.052, -118.244, 2),
        new("United States", "Chicago", 41.878, -87.630, 2),
        new("United States", "Houston", 29.760, -95.370, 2),
        new("Canada", "Toronto", 43.653, -79.383, 2),
        new("Canada", "Vancouver", 49.283, -123.121, 2),
        new("Australia", "Sydney", -33.869, 151.209, 3),
        new("Australia", "Melbourne", -37.814, 144.963, 3),
        new("Germany", "Berlin", 52.520, 13.405, 3),
        new("France", "Paris", 48.857, 2.352, 12),
        new("Netherlands", "Amsterdam", 52.368, 4.904, 3),
        new("Japan", "Tokyo", 35.676, 139.650, 3),
        new("South Korea", "Seoul", 37.567, 126.978, 3),
    ];

    private static readonly Dictionary<string, MalaysiaZone> MalaysiaByCode =
        MalaysiaZones.ToDictionary(z => z.Code, StringComparer.OrdinalIgnoreCase);

    public static MalaysiaZone? FindMalaysiaZone(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : MalaysiaByCode.GetValueOrDefault(code.Trim());

    public static GlobalPlace? FindGlobalPlace(string? region, string? place)
    {
        if (string.IsNullOrWhiteSpace(place)) return null;
        var p = place.Trim();
        var r = (region ?? "").Trim();
        return GlobalPlaces.FirstOrDefault(g =>
            string.Equals(g.Name, p, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(r) || string.Equals(g.Region, r, StringComparison.OrdinalIgnoreCase)))
            ?? GlobalPlaces.FirstOrDefault(g => string.Equals(g.Name, p, StringComparison.OrdinalIgnoreCase));
    }

    public static object ToApiPayload() => new
    {
        malaysia = MalaysiaZones
            .GroupBy(z => z.Region)
            .Select(g => new RegionGroup(g.Key, g.Select(z => new PlaceItem(z.Code, $"{z.Code} — {z.Name}", z.Lat, z.Lon, 17)).ToList()))
            .ToList(),
        global = GlobalPlaces
            .GroupBy(p => p.Region)
            .Select(g => new RegionGroup(g.Key, g.Select(p => new PlaceItem(p.Name, p.Name, p.Lat, p.Lon, p.Method)).ToList()))
            .ToList(),
    };
}
