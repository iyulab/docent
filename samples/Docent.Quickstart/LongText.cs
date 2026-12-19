using System.Text;

namespace Docent.Quickstart;

/// <summary>Writes a handbook as long as a thick book, always the same one.</summary>
internal static class LongText
{
    private static readonly string[] Machines = ["압출기", "사출기", "프레스", "컨베이어", "포장기", "절단기", "도장 부스", "열처리로", "세척기", "검사대", "로봇 팔", "냉각탑"];
    private static readonly string[] Parts = ["베어링", "벨트", "유압 호스", "센서", "차단기", "필터", "윤활 펌프", "모터", "감속기", "배관", "밸브", "전선"];
    private static readonly string[] Signs = ["진동이 커지면", "소리가 달라지면", "온도가 오르면", "압력이 떨어지면", "누유가 보이면", "속도가 느려지면", "경고등이 켜지면"];
    private static readonly string[] Actions = ["운전을 멈추고 점검한다", "부품을 새것으로 바꾼다", "담당자에게 알리고 기록한다", "나사를 다시 조인다", "윤활유를 보충한다", "전원을 내리고 식을 때까지 기다린다", "교정값을 다시 잰다"];

    public static string Write(out (string Where, string Question, string Words)[] landmarks)
    {
        landmarks =
        [
            ("at the beginning", "옥상 물탱크 청소는 누가 맡나요?", "옥상 물탱크 청소는 시설팀의 봄철 당번이 맡는다."),
            ("in the middle", "통근 버스 분실물은 어디에 보관하나요?", "통근 버스에서 나온 분실물은 경비실 초록 상자에 두 주 동안 보관한다."),
            ("at the end", "창립 기념일 케이크는 어느 가게에 주문하나요?", "창립 기념일 케이크는 후문 맞은편 빵집에 사흘 전에 주문한다."),
        ];
        var random = new Random(20260412);
        var text = new StringBuilder("# 공장 운영 편람\n\n");
        const int chapters = 60;
        for (var chapter = 1; chapter <= chapters; chapter++)
        {
            var machine = Machines[chapter % Machines.Length];
            text.Append($"## 제{chapter}장 {machine} 관리\n\n");
            if (chapter == 1) text.Append(landmarks[0].Words).Append("\n\n");
            if (chapter == chapters / 2) text.Append(landmarks[1].Words).Append("\n\n");
            for (var section = 1; section <= 5; section++)
            {
                var part = Parts[random.Next(Parts.Length)];
                text.Append($"### {chapter}.{section} {part}\n\n");
                for (var paragraph = 0; paragraph < 3; paragraph++)
                {
                    for (var sentence = 0; sentence < 8; sentence++)
                        text.Append($"{machine}의 {part}에서 {Signs[random.Next(Signs.Length)]} {random.Next(1, 60)}분 안에 {Actions[random.Next(Actions.Length)]}. ");
                    text.Append("\n\n");
                }
            }

            if (chapter == chapters) text.Append(landmarks[2].Words).Append('\n');
        }

        return text.ToString();
    }
}
