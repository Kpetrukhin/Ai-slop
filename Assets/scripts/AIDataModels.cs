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
    public class SceneDirectorResponse
    {
        public int durationTicks;
        public string dialogueText;
        public string speakerName;
        public string emotion; // neutral, angry, sad, scared, happy

        // Модификаторы костей и анимаций
        public float headTilt;
        public bool isShaking;
        public bool showMuteSign;

        // Теги для генерации/поиска 3 кадров (ИИ №3 Художник)
        public string[] artTags;

        // Команды камеры
        public bool zoomDialogue;
        public bool cameraShake;

        // Триггеры мира
        public bool worldShiftApocalypse;
        public bool glitchBreak;

        // 2 базовых выбора для крестовины (Влево / Вправо) с тональностью
        public ChoiceOption choiceLeft;
        public ChoiceOption choiceRight;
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
        public const string SceneDirectorGbnf = @"
root ::= ""{"" ws 
  ""\""dialogueText\"":"" ws string "","" ws
  ""\""speakerName\"":"" ws string "","" ws
  ""\""emotion\"":"" ws string "","" ws
  ""\""headTilt\"":"" ws number "","" ws
  ""\""isShaking\"":"" ws boolean "","" ws
  ""\""showMuteSign\"":"" ws boolean "","" ws
  ""\""artTags\"":"" ws stringlist "","" ws
  ""\""zoomDialogue\"":"" ws boolean "","" ws
  ""\""cameraShake\"":"" ws boolean "","" ws
  ""\""worldShiftApocalypse\"":"" ws boolean "","" ws
  ""\""glitchBreak\"":"" ws boolean "","" ws
  ""\""choiceLeft\"":"" ws choiceobj "","" ws
  ""\""choiceRight\"":"" ws choiceobj "","" ws
  ""\""durationTicks\"":"" ws integer ws
""}""

choiceobj ::= ""{"" ws ""\""text\"":"" ws string "","" ws ""\""tone\"":"" ws toneenum ws ""}""
toneenum ::= ""\""aggressive\"""" | ""\""kind\"""" | ""\""neutral\""""
string ::= ""\"""" ([^""\\\x7F\x00-\x1F] | ""\\"" ([""\\/bfnrt] | ""u"" [0-9a-fA-F]{4}))* ""\""""
integer ::= [0-9]+
number ::= ""-""? ([0-9] | [1-9] [0-9]*) (""."" [0-9]+)?
boolean ::= ""true"" | ""false""
stringlist ::= ""["" ws (string ("","" ws string)*)? ws ""]""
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
