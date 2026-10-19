
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySql.Data.MySqlClient;

public static class ArticleUtil
{


private static ArticleClassificationResult ParseClassification(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new Exception("Empty classification response");

        // Try to extract JSON block if needed
        int start = raw.IndexOf("{");
        int end = raw.LastIndexOf("}");

        if (start >= 0 && end > start)
            raw = raw.Substring(start, end - start + 1);

        return JsonSerializer.Deserialize<ArticleClassificationResult>(
            raw,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }
        ) ?? throw new Exception("Failed to parse classification JSON");
    }


    public static async Task<string> GetCategoryLabelsAsync(HttpClient httpClient, List<string> messages, string apiKey, string apiEndpoint,
       string model = "llama-3.3-70b-versatile")
    {
        var payload = new
        {
            model = model,
            messages = messages.Select(x => new { role = "user", content = x }).ToArray(),
            temperature = 0.2
        };

        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        httpClient.DefaultRequestHeaders.Clear();
        httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey);
        var response = await httpClient.PostAsync(apiEndpoint, content);
        response.EnsureSuccessStatusCode();

        var responseJson = await response.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(responseJson);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString()!;
    }

        public static async Task UpdateTagRanksAsync(MySqlConnection connectionStory, List<string>? tags)
    {
        if (tags == null || tags.Count == 0) return;
        try
        {
            var updateCmd = new MySql.Data.MySqlClient.MySqlCommand();
            updateCmd.Connection = connectionStory;
            updateCmd.CommandText = "UPDATE story_tags_rank SET tag_rank = tag_rank+1 WHERE tag IN (" +
                string.Join(",", tags.Select(_ => "?")) + ")";
            updateCmd.Parameters.AddRange(tags.Select(x => new MySqlParameter("", x)).ToArray());

            if (await updateCmd.ExecuteNonQueryAsync() == 0)
            {
                var insertCmd = new MySql.Data.MySqlClient.MySqlCommand();
                insertCmd.Connection = connectionStory;
                insertCmd.CommandText = "INSERT INTO story_tags_rank (tag, tag_rank) VALUES (" +
                    string.Join(",1),(", tags.Select(_ => "?")) + ",1)";
                insertCmd.Parameters.AddRange(tags.Select(x => new MySqlParameter("", x)).ToArray());
                await insertCmd.ExecuteNonQueryAsync();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("Could not update tag ranks: {0}", ex.Message);
        }
    }

    public static async Task PublishToGorseAsync(

        ServerSettings serverSettings,
        HttpClient httpClient,
        StorySavedModel storyModel)
    {

        var strb = new StringBuilder((string.IsNullOrEmpty(storyModel.StoryTitle) ? storyModel.EmptyTitle : storyModel.StoryTitle) + "\n");
        strb.Append(storyModel.ContentText);
        var textLabelsRaw = await httpClient.PostAsync(
            serverSettings.SpacyEndpoint + (storyModel.LangCode ?? ""),
            new StringContent(strb.ToString(), Encoding.UTF8, "application/text"));
        var textLabels = await JsonSerializer.DeserializeAsync<StoryTextInfoModel>(
            await textLabelsRaw.Content.ReadAsStreamAsync());

        // 1. Build prompt
        var prompt = serverSettings.ArticleClassificationPromptTemplate
            .Replace("{CONTENT}", strb.ToString());

        var categories = new List<string>();
        var labels = new List<string>();

        ArticleClassificationResult? classification = null;

        if (!string.IsNullOrEmpty(serverSettings.GroqAPIKey))
        {
            var messages = new List<string> { prompt };

            var rawResponse = await GetCategoryLabelsAsync(
                httpClient,
                messages,
                serverSettings.GroqAPIKey,
                serverSettings.GroqAPIEndpoint
            );

            classification = ParseClassification(rawResponse);

            // ✅ Normalize category
            if (!string.IsNullOrWhiteSpace(classification.Category))
            {
                var normalizedCategory = Normalize(classification.Category);
                if (!string.IsNullOrEmpty(normalizedCategory))
                    categories.Add(normalizedCategory);
            }

            // ✅ Normalize AI labels
            if (classification.Labels != null)
            {
                labels.AddRange(
                    classification.Labels
                        .Select(x => Normalize(x))
                        .Where(x => !string.IsNullOrEmpty(x))
                        .Select(x => $"topic:{x}")
                );
            }
        }
        else
        {
            categories.Add("general");
        }

        // ✅ Normalize user tags
        if (storyModel.Tags != null)
        {
            labels.AddRange(
                storyModel.Tags
                    .Select(x => Normalize(x))
                    .Where(x => !string.IsNullOrEmpty(x))
                    .Select(x => $"tag:{x}")
            );
        }

        // ✅ Normalize NLP entities
        if (textLabels?.Entities != null)
        {
            labels.AddRange(
                textLabels.Entities
                    .Select(x => Normalize(x))
                    .Where(x => !string.IsNullOrEmpty(x))
                    .Select(x => x)
            );
        }

        // ✅ Normalize language
        if (!string.IsNullOrEmpty(storyModel.LangCode))
        {
            var lang = Normalize(storyModel.LangCode);
            if (!string.IsNullOrEmpty(lang))
                labels.Add($"lang:{lang}");
        }

        // ✅ Normalize location
        if (!string.IsNullOrEmpty(storyModel.Location))
        {
            var loc = Normalize(storyModel.Location);
            if (!string.IsNullOrEmpty(loc))
                labels.Add($"loc:{loc}");
        }

        // ✅ Normalize author
        if (!string.IsNullOrEmpty(storyModel.AuthorName))
        {
            var author = Normalize(storyModel.AuthorName);
            if (!string.IsNullOrEmpty(author))
                labels.Add($"author:{author}");
        }

        // ✅ Final cleanup
        labels = labels
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct()
            .Take(25)
            .ToList();

        categories = categories
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct()
            .ToList();

        // 5. Build Gorse item
        var itemModel = new GorseItemModel
        {
            ItemId = storyModel.SlugTitle,
            IsHidden = false,
            Timestamp = storyModel.Timestamp,
            Categories = categories.ToArray(),
            Labels = new GorseLabels { Topics =  labels.ToArray()}
        };

        var gorseJson = JsonSerializer.Serialize(itemModel);

        // Persist classification in MySQL before publishing labels.
        await SaveStoryTagsAsync(
            serverSettings,
            storyModel,
            classification,
            textLabels
        );

        // 6. Send to Gorse
        httpClient.DefaultRequestHeaders.Clear();

        var gorseResponse = await httpClient.PostAsync(
            serverSettings.GorseAPIEndpoint + "item",
            new StringContent(gorseJson, Encoding.UTF8, "application/json")
        );

        if (!gorseResponse.IsSuccessStatusCode)
        {
            var error = await gorseResponse.Content.ReadAsStringAsync();
            throw new Exception("Could not publish to Gorse: " + error);
        }


    }

    public static async Task SaveStoryTagsAsync(

    ServerSettings serverSettings,
    StorySavedModel story,
    ArticleClassificationResult? classification,
    StoryTextInfoModel? textLabels)
    {
        var tags = new List<(string Tag, string Type)>();

        // 1. AI labels
        if (classification?.Labels != null)
        {
            tags.AddRange(classification.Labels
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => (Normalize(x), "topic")));
        }

        // 2. Category
        if (!string.IsNullOrWhiteSpace(classification?.Category))
        {
            tags.Add((Normalize(classification.Category), "meta"));
            //update/set article category
            story.Category = classification.Category;
        }

        // 3. User tags
        if (story.Tags != null)
        {
            tags.AddRange(story.Tags
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => (Normalize(x), "tag")));
        }

        // 4. NLP entities
        if (textLabels?.Entities != null)
        {
            tags.AddRange(textLabels.Entities
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => (Normalize(x), "entity")));
        }

        // 5. Deduplicate + limit
        var finalTags = tags
            .Where(t => !string.IsNullOrWhiteSpace(t.Tag))
            .Distinct()
            .Take(30)
            .ToList();

        using var conn = new MySqlConnection(serverSettings.MysqlConnectionStoryPop);
        await conn.OpenAsync();
        using var transaction = await conn.BeginTransactionAsync();
        using var live = new MySqlCommand("SELECT slug_title FROM user_stories WHERE slug_title = @slug FOR UPDATE", conn, transaction);
        live.Parameters.AddWithValue("@slug", story.SlugTitle);
        if (await live.ExecuteScalarAsync() == null) throw new InvalidOperationException("Article was removed during classification.");
        using var latest = new MySqlCommand("SELECT log_id FROM user_story_log WHERE slug_title = @slug ORDER BY log_id DESC LIMIT 1 FOR UPDATE", conn, transaction);
        latest.Parameters.AddWithValue("@slug", story.SlugTitle);
        if (Convert.ToInt64(await latest.ExecuteScalarAsync()) != story.StoredLogId)
            throw new InvalidOperationException("Article changed during classification; retry with the current snapshot.");
        if (!string.IsNullOrWhiteSpace(classification?.Category))
        {
            using var update = new MySqlCommand(@"UPDATE user_story_log SET story_compressed = COMPRESS(
                JSON_SET(CAST(UNCOMPRESS(story_compressed) AS CHAR CHARACTER SET utf8mb4), '$.category', @category))
                WHERE log_id = @id AND slug_title = @slug", conn, transaction);
            update.Parameters.AddWithValue("@category", classification.Category);
            update.Parameters.AddWithValue("@id", story.StoredLogId);
            update.Parameters.AddWithValue("@slug", story.SlugTitle);
            await update.ExecuteNonQueryAsync();
        }
        if (finalTags.Count == 0) { await transaction.CommitAsync(); return; }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;

        var values = new List<string>();

        for (int i = 0; i < finalTags.Count; i++)
        {
            values.Add($"(@slug{i}, @tag{i}, @type{i})");

            cmd.Parameters.AddWithValue($"@slug{i}", story.SlugTitle);
            cmd.Parameters.AddWithValue($"@tag{i}", finalTags[i].Tag);
            cmd.Parameters.AddWithValue($"@type{i}", finalTags[i].Type);
        }

        cmd.CommandText = $@"
        INSERT IGNORE INTO story_tags (slug_title, tag, tag_type)
        VALUES {string.Join(",", values)};
    ";

        await cmd.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static string Normalize(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        // 1. Trim + lowercase
        var value = input.Trim().ToLowerInvariant();

        // 2. Normalize unicode (å → a, é → e, etc.)
        value = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();

        foreach (var c in value)
        {
            var unicodeCategory = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
            if (unicodeCategory != System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        value = sb.ToString().Normalize(NormalizationForm.FormC);

        // 3. Replace non-alphanumeric with hyphens
        value = Regex.Replace(value, @"[^a-z0-9]+", "-");

        // 4. Remove duplicate hyphens
        value = Regex.Replace(value, @"-+", "-");

        // 5. Trim hyphens from ends
        value = value.Trim('-');

        // 6. Optional: limit length (important for DB index)
        if (value.Length > 50)
            value = value.Substring(0, 50);

        return value;
    }

    // Read only the authoritative snapshot of a live article. Missing/corrupt DB data
    // is not silently converted into a successful event that would lose notifications.
    public static async Task<StorySavedModel?> GetAsync(string slugTitle, MySqlConnection connection)
    {
        using var command = new MySqlCommand(@"SELECT l.log_id, CAST(UNCOMPRESS(l.story_compressed) AS CHAR CHARACTER SET utf8mb4)
            FROM user_stories s LEFT JOIN user_story_log l ON l.log_id =
                (SELECT log_id FROM user_story_log WHERE slug_title = s.slug_title ORDER BY log_id DESC LIMIT 1)
            WHERE s.slug_title = @slug LIMIT 1", connection);
        command.Parameters.AddWithValue("@slug", slugTitle);
        using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        if (reader.IsDBNull(0) || reader.IsDBNull(1)) throw new InvalidDataException("Live article snapshot is missing or cannot be decompressed.");
        var story = JsonSerializer.Deserialize<StorySavedModel>(reader.GetString(1))
            ?? throw new InvalidDataException("Article snapshot is empty.");
        story.StoredLogId = reader.GetInt64(0);
        return story;
    }
}
