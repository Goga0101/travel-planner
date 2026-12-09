namespace TravelPlanner.Application.Common;

/// <summary>
/// Georgian names of cities outside the curated catalog (the world airport list is in English only): Georgia's own cities
/// and the places most often flown to from them. Keyed by IATA city code.
/// </summary>
public static class GeorgianCityNames
{
    private static readonly Dictionary<string, string> ByCityCode = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TBS"] = "თბილისი", // Tbilisi, GE
        ["BUS"] = "ბათუმი", // Batumi, GE
        ["KUT"] = "ქუთაისი", // Kutaisi, GE
        ["AGP"] = "მალაგა", // Malaga, ES
        ["AYT"] = "ანტალია", // Antalya, TR
        ["BJV"] = "ბოდრუმი", // Bodrum, TR
        ["DLM"] = "დალამანი", // Dalaman, TR
        ["IZM"] = "იზმირი", // Izmir, TR
        ["ANK"] = "ანკარა", // Ankara, TR
        ["TZX"] = "ტრაბზონი", // Trabzon, TR
        ["SSH"] = "შარმ-ელ-შეიხი", // Sharm el Sheikh, EG
        ["HRG"] = "ჰურგადა", // Hurghada, EG
        ["BAK"] = "ბაქო", // Baku, AZ
        ["EVN"] = "ერევანი", // Yerevan, AM
        ["TLV"] = "თელ-ავივი", // Tel Aviv Yafo, IL
        ["DOH"] = "დოჰა", // Doha, QA
        ["AUH"] = "აბუ-დაბი", // Abu Dhabi, AE
        ["SHJ"] = "შარჯა", // Sharjah, AE
        ["RUH"] = "ერ-რიადი", // Riyadh, SA
        ["JED"] = "ჯიდა", // Jeddah, SA
        ["NCE"] = "ნიცა", // Nice, FR
        ["LYS"] = "ლიონი", // Lyon, FR
        ["MRS"] = "მარსელი", // Marseille, FR
        ["BOD"] = "ბორდო", // Bordeaux, FR
        ["TLS"] = "ტულუზა", // Toulouse, FR
        ["FRA"] = "ფრანკფურტი", // Frankfurt, DE
        ["HAM"] = "ჰამბურგი", // Hamburg, DE
        ["CGN"] = "კიოლნი", // Cologne, DE
        ["DUS"] = "დიუსელდორფი", // Dusseldorf, DE
        ["STR"] = "შტუტგარტი", // Stuttgart, DE
        ["DTM"] = "დორტმუნდი", // Dortmund, DE
        ["FMM"] = "მემინგენი", // Memmingen, DE
        ["NUE"] = "ნიურნბერგი", // Nuremberg, DE
        ["LEJ"] = "ლაიფციგი", // Leipzig/Halle, DE
        ["ZRH"] = "ციურიხი", // Zurich, CH
        ["GVA"] = "ჟენევა", // Geneva, CH
        ["EAP"] = "ბაზელი", // Basel, CH
        ["BRU"] = "ბრიუსელი", // Brussels, BE
        ["EIN"] = "ეინდჰოვენი", // Eindhoven, NL
        ["OSL"] = "ოსლო", // Oslo, NO
        ["STO"] = "სტოკჰოლმი", // Stockholm, SE
        ["HEL"] = "ჰელსინკი", // Helsinki, FI
        ["RIX"] = "რიგა", // Riga, LV
        ["VNO"] = "ვილნიუსი", // Vilnius, LT
        ["TLL"] = "ტალინი", // Tallinn, EE
        ["IEV"] = "კიევი", // Kyiv, UA
        ["MSQ"] = "მინსკი", // Minsk, BY
        ["MOW"] = "მოსკოვი", // Moscow, RU
        ["LED"] = "სანქტ-პეტერბურგი", // Saint Petersburg, RU
        ["BUH"] = "ბუქარესტი", // Bucharest, RO
        ["SOF"] = "სოფია", // Sofia, BG
        ["BEG"] = "ბელგრადი", // Belgrade, RS
        ["SKG"] = "სალონიკი", // Thessaloniki, GR
        ["NAP"] = "ნეაპოლი", // Naples, IT
        ["FLR"] = "ფლორენცია", // Florence, IT
        ["BLQ"] = "ბოლონია", // Bologna, IT
        ["PSA"] = "პიზა", // Pisa, IT
        ["BRI"] = "ბარი", // Bari, IT
        ["CTA"] = "კატანია", // Catania, IT
        ["VLC"] = "ვალენსია", // Valencia, ES
        ["SVQ"] = "სევილია", // Sevilla, ES
        ["PMI"] = "პალმა-დე-მალიორკა", // Palma, ES
        ["OPO"] = "პორტო", // Porto, PT
        ["DUB"] = "დუბლინი", // Dublin, IE
        ["EDI"] = "ედინბურგი", // Edinburgh, GB
        ["MAN"] = "მანჩესტერი", // Manchester, GB
        ["BTS"] = "ბრატისლავა", // Bratislava, SK
        ["LJU"] = "ლიუბლიანა", // Ljubljana, SI
        ["ZAG"] = "ზაგრები", // Zagreb, HR
        ["SPU"] = "სპლიტი", // Split, HR
        ["DBV"] = "დუბროვნიკი", // Dubrovnik, HR
        ["TIA"] = "ტირანა", // Tirana, AL
        ["TGD"] = "პოდგორიცა", // Podgorica, ME
        ["TIV"] = "ტივატი", // Tivat, ME
        ["RMO"] = "კიშინიოვი", // Chisinau, MD
        ["GDN"] = "გდანსკი", // Gdansk, PL
        ["WRO"] = "ვროცლავი", // Wroclaw, PL
        ["KTW"] = "კატოვიცე", // Katowice, PL
        ["SZG"] = "ზალცბურგი", // Salzburg, AT
        ["INN"] = "ინსბრუკი", // Innsbruck, AT
        ["PFO"] = "პაფოსი", // Paphos, CY
        ["HER"] = "ჰერაკლიონი", // Heraklion, GR
        ["RHO"] = "როდოსი", // Rhodes, GR
        ["JTR"] = "სანტორინი", // Thira, GR
        ["ALA"] = "ალმათი", // Almaty, KZ
        ["NQZ"] = "ასტანა", // Astana, KZ
        ["TAS"] = "ტაშკენტი", // Tashkent, UZ
        ["THR"] = "თეირანი", // Tehran, IR
        ["BJS"] = "პეკინი", // Beijing, CN
        ["SHA"] = "შანხაი", // Shanghai, CN
        ["BOM"] = "მუმბაი", // Mumbai, IN
        ["MLE"] = "მალე", // Male, MV
        ["HKT"] = "პუკეტი", // Phuket, TH
        ["HAN"] = "ჰანოი", // Hanoi, VN
        ["SGN"] = "ჰოშიმინი", // Ho Chi Minh City, VN
        ["MNL"] = "მანილა", // Manila, PH
        ["JKT"] = "ჯაკარტა", // Jakarta, ID
        ["OSA"] = "ოსაკა", // Osaka, JP
        ["KTM"] = "კატმანდუ", // Kathmandu, NP
        ["CMB"] = "კოლომბო", // Colombo, LK
        ["JNB"] = "იოჰანესბურგი", // Johannesburg, ZA
        ["NBO"] = "ნაირობი", // Nairobi, KE
        ["ZNZ"] = "ზანზიბარი", // Zanzibar, TZ
        ["CMN"] = "კასაბლანკა", // Casablanca, MA
        ["TUN"] = "ტუნისი", // Tunis, TN
        ["AMM"] = "ამანი", // Amman, JO
        ["BEY"] = "ბეირუთი", // Beirut, LB
        ["WAS"] = "ვაშინგტონი", // Washington, US
        ["CHI"] = "ჩიკაგო", // Chicago, US
        ["SFO"] = "სან-ფრანცისკო", // San Francisco, US
        ["LAS"] = "ლას-ვეგასი", // Las Vegas, US
        ["BOS"] = "ბოსტონი", // Boston, US
        ["YMQ"] = "მონრეალი", // Montreal, CA
        ["YVR"] = "ვანკუვერი", // Vancouver, CA
        ["MEX"] = "მეხიკო", // Mexico City, MX
        ["HAV"] = "ჰავანა", // Havana, CU
        ["MLA"] = "მალტა", // Malta, MT
    };

    public static string? For(string cityCode) => ByCityCode.GetValueOrDefault(cityCode);

    /// <summary>City codes whose Georgian name starts with <paramref name="prefix"/>.</summary>
    public static IEnumerable<string> StartingWith(string prefix) =>
        ByCityCode.Where(kv => kv.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key);
}
