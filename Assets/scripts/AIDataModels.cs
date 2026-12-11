using System;
using System.Collections.Generic;

namespace GameAI.Core
{
    [Serializable]
    public class ChoiceOption
    {
        public string text;
        public string tone; // "aggressive", "kind", "neutral"
    }

    [Serializable]
    public class SceneBeat
    {
        // Скрытое режиссёрское описание действия в кадре (не выводится в UI игроку)
        public string actionDescription;

        // Имя говорящего (например "Аня") или пусто, если кадр без слов
        public string speakerName;

        // Только прямая речь персонажа для вывода в DialogueBoxUI (пусто, если кадр без слов)
        public string dialogueLine;

        // Эмоция: neutral, angry, sad, scared, happy
        public string emotion;

        // Длительность бита (40–50 тиков при 10 тиках/сек)
        public int durationTicks;

        // Позы манекена и управление камерой (проставляются Агентом 2 — Постановщиком визуала)
        public float headTilt;
        public float bodyLean;
        public float shakeIntensity;
        public string handPose; // idle, pointing, defensive, crossed, reaching, head_hold
        public float cameraZoom; // 0.8–2.2 (1.0 = общий план, 1.4 = средний, 1.8 = крупный)

        // Теги для будущего генератора кадров (3 коротких тега на английском)
        public string[] artTags;
    }

    [Serializable]
    public class SceneDirectorResponse
    {
        // Последовательность из 3–4 битов (чередование действий и реплик персонажей)
        public List<SceneBeat> beats = new List<SceneBeat>();

        // 2 базовых выбора игрока от 1-го лица для крестовины (Влево / Вправо)
        public ChoiceOption choiceLeft;
        public ChoiceOption choiceRight;

        // Опциональная JSON-схема локации для SceneBuilder25D (если сгенерирована заранее)
        public string sceneLayoutJson;

        // Свойства совместимости (игнорируются JsonUtility, сохраняют работоспособность вспомогательных скриптов вроде AITestRunner)
        public string dialogueText
        {
            get
            {
                SceneBeat beat = GetPrimaryBeatForSummary();
                if (beat == null) return string.Empty;
                return !string.IsNullOrWhiteSpace(beat.dialogueLine) ? beat.dialogueLine : beat.actionDescription;
            }
        }

        public string speakerName => GetPrimaryBeatForSummary()?.speakerName ?? string.Empty;
        public string emotion => GetPrimaryBeatForSummary()?.emotion ?? "neutral";
        public string[] artTags => GetPrimaryBeatForSummary()?.artTags;

        private SceneBeat GetPrimaryBeatForSummary()
        {
            if (beats == null || beats.Count == 0) return null;

            for (int i = 0; i < beats.Count; i++)
            {
                if (beats[i] != null && !string.IsNullOrWhiteSpace(beats[i].dialogueLine))
                {
                    return beats[i];
                }
            }

            return beats[0];
        }
    }

    // Промежуточная модель ответа Агента 1 (writerAgent — Сценарист)
    [Serializable]
    public class WriterBeat
    {
        public string actionDescription;
        public string speakerName;
        public string dialogueLine;
        public string emotion;
        public int durationTicks;
    }

    [Serializable]
    public class WriterResponse
    {
        public List<WriterBeat> beats = new List<WriterBeat>();
        public ChoiceOption choiceLeft;
        public ChoiceOption choiceRight;
    }

    // Промежуточная модель ответа Агента 2 (directorAgent — Постановщик визуала)
    [Serializable]
    public class DirectorBeatCommand
    {
        public int beatIndex;
        public float headTilt;
        public float bodyLean;
        public float shakeIntensity;
        public string handPose;
        public float cameraZoom;
        public string[] artTags;
    }

    [Serializable]
    public class DirectorVisualResponse
    {
        public List<DirectorBeatCommand> beatDirections = new List<DirectorBeatCommand>();
    }

    [Serializable]
    public class RealityCheckResponse
    {
        public List<string> completedSteps;
        public string failReason;
        public bool isSuccess;
    }

    public static class AIGrammars
    {
        public const string WriterGbnf = @"
root ::= ""{"" ws
  ""\""beats\"":"" ws beatlist "","" ws
  ""\""choiceLeft\"":"" ws choiceobj "","" ws
  ""\""choiceRight\"":"" ws choiceobj ws
""}""

beatlist ::= ""["" ws writerbeat "","" ws writerbeat "","" ws writerbeat ("","" ws writerbeat)? ws ""]""

writerbeat ::= ""{"" ws
  ""\""actionDescription\"":"" ws string "","" ws
  ""\""speakerName\"":"" ws string "","" ws
  ""\""dialogueLine\"":"" ws string "","" ws
  ""\""emotion\"":"" ws emotionenum "","" ws
  ""\""durationTicks\"":"" ws integer ws
""}""

choiceobj ::= ""{"" ws ""\""text\"":"" ws string "","" ws ""\""tone\"":"" ws toneenum ws ""}""
emotionenum ::= ""\""neutral\"""" | ""\""angry\"""" | ""\""sad\"""" | ""\""scared\"""" | ""\""happy\""""
toneenum ::= ""\""aggressive\"""" | ""\""kind\"""" | ""\""neutral\""""
string ::= ""\"""" ([^""\\\x7F\x00-\x1F] | ""\\"" ([""\\/bfnrt] | ""u"" [0-9a-fA-F]{4}))* ""\""""
integer ::= [0-9]+
ws ::= [ \t\n\r]*";

        public const string DirectorVisualGbnf = @"
root ::= ""{"" ws
  ""\""beatDirections\"":"" ws directionlist ws
""}""

directionlist ::= ""["" ws beatdir ("","" ws beatdir)* ws ""]""

beatdir ::= ""{"" ws
  ""\""beatIndex\"":"" ws integer "","" ws
  ""\""headTilt\"":"" ws number "","" ws
  ""\""bodyLean\"":"" ws number "","" ws
  ""\""shakeIntensity\"":"" ws number "","" ws
  ""\""handPose\"":"" ws handposeenum "","" ws
  ""\""cameraZoom\"":"" ws number "","" ws
  ""\""artTags\"":"" ws taglist ws
""}""

handposeenum ::= ""\""idle\"""" | ""\""pointing\"""" | ""\""defensive\"""" | ""\""crossed\"""" | ""\""reaching\"""" | ""\""head_hold\""""
taglist ::= ""["" ws string ("","" ws string ("","" ws string)?)? ws ""]""
string ::= ""\"""" ([^""\\\x7F\x00-\x1F] | ""\\"" ([""\\/bfnrt] | ""u"" [0-9a-fA-F]{4}))* ""\""""
integer ::= [0-9]+
number ::= ""-""? ([0-9] | [1-9] [0-9]*) (""."" [0-9]+)?
ws ::= [ \t\n\r]*";

        public const string RealityCheckGbnf = @"
root ::= ""{"" ws
  ""\""completedSteps\"":"" ws stringlist "","" ws
  ""\""failReason\"":"" ws string "","" ws
  ""\""isSuccess\"":"" ws boolean ws
""}""

string ::= ""\"""" ([^""\\\x7F\x00-\x1F] | ""\\"" ([""\\/bfnrt] | ""u"" [0-9a-fA-F]{4}))* ""\""""
boolean ::= ""true"" | ""false""
stringlist ::= ""["" ws (string ("","" ws string)*)? ws ""]""
ws ::= [ \t\n\r]*";
    }
}
