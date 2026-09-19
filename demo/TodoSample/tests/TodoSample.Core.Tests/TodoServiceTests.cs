using TodoSample.Core;

namespace TodoSample.Core.Tests;

public class TodoServiceTests
{
    [Fact]
    public void Add_WithValidTitle_ReturnsTodoItemWithExpectedValues()
    {
        var service = new TodoService();
        var before = DateTimeOffset.UtcNow;

        var item = service.Add("Write tests");

        var after = DateTimeOffset.UtcNow;
        Assert.NotEqual(Guid.Empty, item.Id);
        Assert.Equal("Write tests", item.Title);
        Assert.False(item.IsCompleted);
        Assert.True(item.CreatedAtUtc >= before);
        Assert.True(item.CreatedAtUtc <= after);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Add_WithNullOrWhitespaceTitle_ThrowsArgumentException(string? title)
    {
        var service = new TodoService();

        Assert.Throws<ArgumentException>(() => service.Add(title!));
    }

    [Fact]
    public void GetAll_ReturnsSnapshotThatIsNotAffectedByLaterAddOrComplete()
    {
        var service = new TodoService();
        var original = service.Add("Original item");

        var snapshot = service.GetAll();

        service.Add("Added later");
        var completed = service.Complete(original.Id);
        var current = service.GetAll();

        Assert.True(completed);
        Assert.Single(snapshot);
        Assert.Equal(original, snapshot[0]);
        Assert.False(snapshot[0].IsCompleted);

        Assert.Equal(2, current.Count);
        var updatedOriginal = Assert.Single(current, item => item.Id == original.Id);
        Assert.True(updatedOriginal.IsCompleted);
    }

    [Fact]
    public void SearchByTitle_WithSingleMatchingItem_ReturnsMatchingItem()
    {
        var service = new TodoService();
        var matchingItem = service.Add("Write integration tests");
        service.Add("Review pull request");
        service.Add("Deploy application");

        var results = service.SearchByTitle("integration");

        var item = Assert.Single(results);
        Assert.Equal(matchingItem.Id, item.Id);
        Assert.Equal("Write integration tests", item.Title);
    }

    [Fact]
    public void SearchByTitle_WithMultipleMatchingItems_ReturnsAllMatches()
    {
        var service = new TodoService();
        var firstMatch = service.Add("Write API tests");
        var secondMatch = service.Add("Write UI tests");
        var thirdMatch = service.Add("Write load tests");
        service.Add("Review release notes");

        var results = service.SearchByTitle("Write");

        Assert.Equal(3, results.Count);
        Assert.Contains(results, item => item.Id == firstMatch.Id && item.Title == "Write API tests");
        Assert.Contains(results, item => item.Id == secondMatch.Id && item.Title == "Write UI tests");
        Assert.Contains(results, item => item.Id == thirdMatch.Id && item.Title == "Write load tests");
    }

    [Fact]
    public void SearchByTitle_WithDifferentLetterCase_ReturnsMatchesCaseInsensitively()
    {
        var service = new TodoService();
        var matchingItem = service.Add("Prepare Sprint Demo");
        service.Add("Plan retrospective");

        var results = service.SearchByTitle("sPrInT");

        var item = Assert.Single(results);
        Assert.Equal(matchingItem.Id, item.Id);
        Assert.Equal("Prepare Sprint Demo", item.Title);
    }

    [Fact]
    public void SearchByTitle_WithNoMatchingItems_ReturnsEmptyResult()
    {
        var service = new TodoService();
        service.Add("Write documentation");
        service.Add("Fix build pipeline");

        var results = service.SearchByTitle("database");

        Assert.Empty(results);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SearchByTitle_WithNullOrWhitespaceKeyword_ReturnsEmptyResult(string? keyword)
    {
        var service = new TodoService();
        service.Add("Write documentation");
        service.Add("Fix build pipeline");

        var results = service.SearchByTitle(keyword);

        Assert.Empty(results);
    }

    [Fact]
    public void GetByCompletionStatus_ForIncompleteItems_ReturnsMatchesInInsertionOrder()
    {
        var service = new TodoService();
        var firstIncomplete = service.Add("First incomplete");
        var completed = service.Add("Completed");
        var secondIncomplete = service.Add("Second incomplete");
        Assert.True(service.Complete(completed.Id));

        var results = service.GetByCompletionStatus(false);

        Assert.Equal(2, results.Count);
        Assert.Equal(firstIncomplete.Id, results[0].Id);
        Assert.Equal(firstIncomplete.Title, results[0].Title);
        Assert.False(results[0].IsCompleted);
        Assert.Equal(secondIncomplete.Id, results[1].Id);
        Assert.Equal(secondIncomplete.Title, results[1].Title);
        Assert.False(results[1].IsCompleted);
    }

    [Fact]
    public void GetByCompletionStatus_ForCompletedItems_ReturnsMatchesInInsertionOrder()
    {
        var service = new TodoService();
        var firstCompleted = service.Add("First completed");
        service.Add("Incomplete");
        var secondCompleted = service.Add("Second completed");
        Assert.True(service.Complete(firstCompleted.Id));
        Assert.True(service.Complete(secondCompleted.Id));

        var results = service.GetByCompletionStatus(true);

        Assert.Equal(2, results.Count);
        Assert.Equal(firstCompleted.Id, results[0].Id);
        Assert.Equal(firstCompleted.Title, results[0].Title);
        Assert.True(results[0].IsCompleted);
        Assert.Equal(secondCompleted.Id, results[1].Id);
        Assert.Equal(secondCompleted.Title, results[1].Title);
        Assert.True(results[1].IsCompleted);
    }

    [Fact]
    public void GetByCompletionStatus_WithNoMatchingItems_ReturnsEmptyResult()
    {
        var service = new TodoService();
        service.Add("Incomplete item");

        var results = service.GetByCompletionStatus(true);

        Assert.Empty(results);
    }

    [Fact]
    public void GetByCompletionStatus_ReturnsStableSnapshotAfterCompleteDeleteAndAdd()
    {
        var service = new TodoService();
        var itemToComplete = service.Add("Complete after query");
        var itemToDelete = service.Add("Delete after query");

        var snapshot = service.GetByCompletionStatus(false);

        Assert.True(service.Complete(itemToComplete.Id));
        Assert.True(service.Delete(itemToDelete.Id));
        var addedItem = service.Add("Add after query");
        var current = service.GetAll();
        var currentCompletedItem = Assert.Single(current, item => item.Id == itemToComplete.Id);
        Assert.True(currentCompletedItem.IsCompleted);
        Assert.DoesNotContain(current, item => item.Id == itemToDelete.Id);
        Assert.Contains(current, item => item.Id == addedItem.Id);

        Assert.Equal(2, snapshot.Count);
        Assert.Equal(itemToComplete.Id, snapshot[0].Id);
        Assert.Equal(itemToComplete.Title, snapshot[0].Title);
        Assert.False(snapshot[0].IsCompleted);
        Assert.Equal(itemToComplete.CreatedAtUtc, snapshot[0].CreatedAtUtc);
        Assert.Equal(itemToDelete.Id, snapshot[1].Id);
        Assert.Equal(itemToDelete.Title, snapshot[1].Title);
        Assert.False(snapshot[1].IsCompleted);
        Assert.Equal(itemToDelete.CreatedAtUtc, snapshot[1].CreatedAtUtc);
    }

    [Fact]
    public void Complete_WithExistingId_ReturnsTrueAndMarksItemCompleted()
    {
        var service = new TodoService();
        var item = service.Add("Complete me");

        var result = service.Complete(item.Id);

        var items = service.GetAll();
        var completedItem = Assert.Single(items);
        Assert.True(result);
        Assert.Equal(item.Id, completedItem.Id);
        Assert.True(completedItem.IsCompleted);
    }

    [Fact]
    public void Complete_WithMissingId_ReturnsFalse()
    {
        var service = new TodoService();

        var result = service.Complete(Guid.NewGuid());

        Assert.False(result);
    }

    [Fact]
    public void Delete_WithExistingId_ReturnsTrue()
    {
        var service = new TodoService();
        var item = service.Add("Delete me");

        var result = service.Delete(item.Id);

        Assert.True(result);
    }

    [Fact]
    public void Delete_WithMissingId_ReturnsFalse()
    {
        var service = new TodoService();
        service.Add("Keep me");

        var result = service.Delete(Guid.NewGuid());

        Assert.False(result);
    }

    [Fact]
    public void Delete_WithExistingId_RemovesItemFromObservableState()
    {
        var service = new TodoService();
        var first = service.Add("First item");
        var second = service.Add("Second item");

        var result = service.Delete(first.Id);

        var items = service.GetAll();
        var remainingItem = Assert.Single(items);
        Assert.True(result);
        Assert.Equal(second.Id, remainingItem.Id);
        Assert.DoesNotContain(items, item => item.Id == first.Id);
    }
}
