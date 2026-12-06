using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Builders;

public class AdditionaFileBuilder(Options options, ILogger logger)
{
    private void CreateDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public async Task Build(Book book)
    {
        var additionalPath = BookNameBuilder.BuildFileStem(options.BookNamePattern, book, options.SelectedChapterRange);
        if (!string.IsNullOrWhiteSpace(options.SavePath))
        {
            additionalPath = Path.Combine(options.SavePath, additionalPath);
        }

        CreateDirectory(additionalPath);

        if (options.HasAdditionalType(AdditionalTypeEnum.Images))
        {
            logger.LogInformation("Начинаю сохранение изображений из книги");
            foreach (var chapter in book.Chapters ?? [])
            {
                if (!chapter.Images.Any())
                {
                    logger.LogInformation($"В главе {chapter.Title.CoverQuotes()} нет изображений");
                    continue;
                }

                var subPath = Path.Combine(additionalPath, AdditionalTypeEnum.Images.ToString(), chapter.Title.RemoveInvalidChars());
                CreateDirectory(subPath);

                logger.LogInformation($"Начинаю сохранение изображений из части {chapter.Title.CoverQuotes()}");
                var c = 0;
                foreach (var image in chapter.Images)
                {
                    var fileName = Path.Combine(subPath, $"{++c}{Path.GetExtension(image.FullName)}".RemoveInvalidChars());
                    await File.WriteAllBytesAsync(fileName, image.Content);
                }

                logger.LogInformation($"Cохранение изображений из части {chapter.Title.CoverQuotes()} завершено");
            }

            logger.LogInformation("Сохранение изображений из книги завешено");

            // Флаг отдельной обложки действует и на экспорт дополнительных изображений.
            // Встроенную обложку EPUB/FB2 он не меняет.
            if (options.Cover && book.Cover != null)
            {
                var subPath = Path.Combine(additionalPath, AdditionalTypeEnum.Images.ToString());
                CreateDirectory(subPath);

                var fileName = Path.Combine(subPath, $"Cover{Path.GetExtension(book.Cover.FullName)}".RemoveInvalidChars());
                await File.WriteAllBytesAsync(fileName, book.Cover.Content);
                logger.LogInformation($"Обложка сохранена отдельным файлом {fileName.CoverQuotes()}");
            }
        }

        if (book.AdditionalFiles.Collection.Count == 0)
        {
            logger.LogInformation("Других вложений нет");
            return;
        }

        foreach (var files in book.AdditionalFiles.Collection)
        {
            // В коллекции могут быть исходники, загруженные для разбора книги, а не для экспорта.
            if (!options.HasAdditionalType(files.Key)) continue;

            var subPath = Path.Combine(additionalPath, files.Key.ToString());
            CreateDirectory(subPath);

            foreach (var file in files.Value)
            {
                var fileName = Path.Combine(subPath, file.FullName.RemoveInvalidChars());
                logger.LogInformation($"Начинаю сохранение дополнительного файла {fileName.CoverQuotes()}");
                await File.WriteAllBytesAsync(fileName, file.Content);
                logger.LogInformation($"Cохранение дополнительного файла {fileName.CoverQuotes()} завершено");
            }
        }
    }
}
