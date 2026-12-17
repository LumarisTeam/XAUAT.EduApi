using EduApi.Data.Models;

namespace XAUAT.EduApi.Interfaces;

public interface IClassroomService
{
    Task<ClassroomFiltersResponse> GetFiltersAsync(
        int campusId,
        string cookie,
        IEnumerable<string?>? requestStudentIds,
        CancellationToken cancellationToken);

    Task<List<FreeRoom>> QueryFreeRoomsAsync(
        FreeRoomQueryRequest query,
        string cookie,
        IEnumerable<string?>? requestStudentIds,
        CancellationToken cancellationToken);
}
