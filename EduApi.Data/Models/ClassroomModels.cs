namespace EduApi.Data.Models;

/// <summary>校区 / 教学楼 / 教室类型的通用选项。</summary>
public sealed class ClassroomOption
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>节次（第一节课 … 第十二节课），按校区不同。</summary>
public sealed class ClassroomUnit
{
    public string Value { get; set; } = "";
    public string Name { get; set; } = "";
    public string Time { get; set; } = "";
    public string DayPart { get; set; } = "";
}

/// <summary>一间空闲教室（已把上游的 building/campus/roomType 展平）。</summary>
public sealed class FreeRoom
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string BuildingName { get; set; } = "";
    public string CampusName { get; set; } = "";
    public string RoomTypeName { get; set; } = "";
    public int Floor { get; set; }
    public int Seats { get; set; }
    public string Remark { get; set; } = "";
}

/// <summary>空教室筛选表单所需的全部数据。</summary>
public sealed class ClassroomFiltersResponse
{
    public List<ClassroomOption> Campuses { get; set; } = [];
    public List<ClassroomOption> RoomTypes { get; set; } = [];
    public List<ClassroomUnit> Units { get; set; } = [];
    public List<ClassroomOption> Buildings { get; set; } = [];
}

/// <summary>空闲教室查询条件（日期模式）。</summary>
public sealed class FreeRoomQueryRequest
{
    public int CampusId { get; set; }

    /// <summary>0 表示全部教学楼。</summary>
    public int BuildingId { get; set; }

    /// <summary>0 表示全部类型。</summary>
    public int RoomTypeId { get; set; }

    /// <summary>yyyy-MM-dd。</summary>
    public string Date { get; set; } = "";

    /// <summary>节次 value 列表，例如 ["1", "2"]。</summary>
    public List<string> Units { get; set; } = [];

    /// <summary>最低容量，null 表示不限。</summary>
    public int? MinSeats { get; set; }
}
